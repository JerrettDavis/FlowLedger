using System.Collections.Concurrent;
using System.Security.Cryptography;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>
/// Owns per-tenant DEKs (ADR 0023 P1): generates, wraps via <see cref="IKeyProvider"/>, stores through <see cref="ITenantKeyStore"/>,
/// unwraps on demand behind a short-TTL cache and reports every KEK unwrap to <see cref="IDekUnwrapAuditor"/>. A cache hit never
/// touches the provider, so the audit trail is one event per tenant/version per TTL window, not per row.
/// </summary>
internal sealed class TenantKeyManager : ITenantKeyManager
{
    private readonly IKeyProvider _provider;
    private readonly ITenantKeyStore _store;
    private readonly IDekUnwrapAuditor _auditor;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<(Guid Tenant, int Version), (byte[] Key, DateTimeOffset Expires)> _cache = new();
    private readonly ConcurrentDictionary<Guid, (int Version, DateTimeOffset Expires)> _latest = new();
    private readonly Lock _gate = new();

    public TenantKeyManager(IKeyProvider provider, ITenantKeyStore store, IDekUnwrapAuditor auditor, TimeProvider clock, TimeSpan ttl)
    {
        _provider = provider;
        _store = store;
        _auditor = auditor;
        _clock = clock;
        _ttl = ttl;
    }

    /// <summary>The newest DEK of the tenant, created on first use.</summary>
    public (int Version, byte[] Key) Current(Guid tenantId)
    {
        // Hot path (a save seals several columns per row): the newest version and its DEK are remembered for the cache TTL, so no
        // directory round trip happens per value. A rotation in this process drops the entry; one elsewhere is picked up at the TTL.
        var now = _clock.GetUtcNow();
        if (_latest.TryGetValue(tenantId, out var known) && known.Expires > now
            && _cache.TryGetValue((tenantId, known.Version), out var hit) && hit.Expires > now)
        {
            return (known.Version, hit.Key);
        }

        var latest = Latest(tenantId);
        if (latest is null)
        {
            lock (_gate)
            {
                latest = Latest(tenantId) ?? Create(tenantId, 1);
            }
        }

        var key = Resolve(latest);
        _latest[tenantId] = (latest.Version, now + _ttl);
        return (latest.Version, key);
    }

    /// <summary>The DEK of an existing version. Never creates a key: an unknown tenant or version is a decryption failure.</summary>
    public byte[] Get(Guid tenantId, int version)
    {
        // Hot path (a list opens several columns per row): a DEK inside its cache lifetime is served without asking the key store, which
        // is a directory database round trip. The TTL is the documented bound on how long a destroyed or rotated key stays usable here.
        if (_cache.TryGetValue((tenantId, version), out var cached) && cached.Expires > _clock.GetUtcNow())
        {
            return cached.Key;
        }

        var record = _store.GetKeys(tenantId).FirstOrDefault(r => r.Version == version)
            ?? throw new EnvelopeDecryptionException("No data key exists for this tenant and version.");
        return Resolve(record);
    }

    /// <summary>Root for blind indexes: the tenant's oldest DEK, so index values survive DEK rotation (they change only with a crypto-shred).</summary>
    public byte[] IndexRoot(Guid tenantId)
    {
        var keys = _store.GetKeys(tenantId);
        if (keys.Count == 0)
        {
            lock (_gate)
            {
                keys = _store.GetKeys(tenantId);
                if (keys.Count == 0)
                {
                    Create(tenantId, 1);
                    keys = _store.GetKeys(tenantId);
                }
            }
        }

        return Resolve(keys.OrderBy(r => r.Version).First());
    }

    public int RotateDek(Guid tenantId)
    {
        lock (_gate)
        {
            var next = (Latest(tenantId)?.Version ?? 0) + 1;
            Create(tenantId, next);
            _latest.TryRemove(tenantId, out _);
            return next;
        }
    }

    public int Rewrap(Guid tenantId)
    {
        var rewritten = 0;
        lock (_gate)
        {
            foreach (var record in _store.GetKeys(tenantId))
            {
                if (string.Equals(record.Wrapped.KekId, _provider.CurrentKekId, StringComparison.Ordinal))
                {
                    continue;
                }

                var dek = Unwrap(record);
                _store.Save(record with { Wrapped = _provider.Wrap(dek, WrapAad(tenantId, record.Version)) });
                _cache.TryRemove((tenantId, record.Version), out _);
                rewritten++;
            }
        }

        return rewritten;
    }

    /// <summary>How many DEK versions the tenant has.</summary>
    public int VersionCount(Guid tenantId) => _store.GetKeys(tenantId).Count;

    /// <summary>
    /// Copies every DEK version of <paramref name="from"/> to <paramref name="to"/>, re-wrapped for the new tenant id (the wrap binds the id), same bytes and same
    /// version numbers, so ciphertext sealed under either id opens with the same key and the blind index root (the oldest DEK) is unchanged (issue #315). A version
    /// <paramref name="to"/> already has is left alone. The source keys are kept: they are what a rollback copies back. Returns how many versions were copied.
    /// </summary>
    public int CopyKeys(Guid from, Guid to)
    {
        var copied = 0;
        lock (_gate)
        {
            var have = _store.GetKeys(to).Select(r => r.Version).ToHashSet();
            foreach (var record in _store.GetKeys(from).OrderBy(r => r.Version))
            {
                if (have.Contains(record.Version))
                {
                    continue;
                }

                var dek = Unwrap(record);
                _store.Save(new TenantKeyRecord(to, record.Version, _provider.Wrap(dek, WrapAad(to, record.Version)), record.CreatedUtc));
                copied++;
            }
        }

        Forget(to);
        return copied;
    }

    /// <summary>Drops this process's cached DEKs of one tenant (after a crypto-shred or a DEK rotation). Other processes keep theirs until the TTL lapses.</summary>
    public void Forget(Guid tenantId)
    {
        _latest.TryRemove(tenantId, out _);
        foreach (var key in _cache.Keys.Where(k => k.Tenant == tenantId))
        {
            _cache.TryRemove(key, out _);
        }
    }

    /// <summary>The configured cache lifetime: how long a running process may keep using a DEK that was just rotated or destroyed elsewhere.</summary>
    public TimeSpan CacheTtl => _ttl;

    /// <summary>Drops every cached DEK (tests, shutdown, key-compromise response).</summary>
    public void ClearCache()
    {
        _cache.Clear();
        _latest.Clear();
    }

    private TenantKeyRecord? Latest(Guid tenantId) => _store.GetKeys(tenantId).OrderByDescending(r => r.Version).FirstOrDefault();

    private TenantKeyRecord Create(Guid tenantId, int version)
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var record = new TenantKeyRecord(tenantId, version, _provider.Wrap(dek, WrapAad(tenantId, version)), _clock.GetUtcNow());
        _store.Save(record);
        _cache[(tenantId, version)] = (dek, _clock.GetUtcNow() + _ttl);
        return record;
    }

    private byte[] Resolve(TenantKeyRecord record)
    {
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue((record.TenantId, record.Version), out var hit) && hit.Expires > now)
        {
            return hit.Key;
        }

        var dek = Unwrap(record);
        _cache[(record.TenantId, record.Version)] = (dek, now + _ttl);
        Evict(now);
        return dek;
    }

    private byte[] Unwrap(TenantKeyRecord record)
    {
        byte[] dek;
        try
        {
            dek = _provider.Unwrap(record.Wrapped, WrapAad(record.TenantId, record.Version));
        }
        catch (CryptographicException ex)
        {
            throw new EnvelopeDecryptionException("The tenant data key could not be unwrapped.", ex);
        }

        _auditor.Unwrapped(new DekUnwrapEvent(record.TenantId, record.Version, record.Wrapped.KekId, _clock.GetUtcNow()));
        return dek;
    }

    private void Evict(DateTimeOffset now)
    {
        foreach (var (key, entry) in _cache)
        {
            if (entry.Expires <= now)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    internal static byte[] WrapAad(Guid tenantId, int version) =>
        System.Text.Encoding.UTF8.GetBytes($"flowledger.dek.v1|{tenantId:D}|{version}");
}
