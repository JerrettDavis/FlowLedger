using System.Collections.Concurrent;
using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>
/// Maps the ledger tenant id a request, job or tool runs as to the name of the shard that holds its rows (ADR 0023 P5). It fails closed:
/// the only input that yields <c>primary</c> is "this tenant has no row in <c>directory.shards</c>" (or is not in the directory at all);
/// a directory error, or a row naming a shard this process has no connection string for, throws rather than guessing.
/// </summary>
internal interface ITenantShardResolver
{
    string Resolve(Guid ledgerTenantId);

    Task<string> ResolveAsync(Guid ledgerTenantId, CancellationToken ct = default);

    /// <summary>Forgets one tenant's cached assignment (after a move). Other processes pick the change up when their entry expires.</summary>
    void Invalidate(Guid ledgerTenantId);

    void InvalidateAll();
}

/// <summary>The tenant is being moved between shards (ADR 0023 P5, shard-move): its rows are fenced, so no request or job may touch them until the move finishes or is rolled back.</summary>
internal sealed class TenantMovingException(Guid tenant)
    : InvalidOperationException($"Tenant {tenant:D} is being moved to another shard and is temporarily unavailable. Retry shortly.")
{
    /// <summary>Directory marker while a move is in flight: <c>moving:&lt;source&gt;:&lt;target&gt;</c>. A colon can never be part of a shard name, so it cannot collide with one.</summary>
    public const string Prefix = "moving:";

    public static string Marker(string source, string target) => Prefix + source + ":" + target;

    /// <summary>Directory marker while a ledger id re-key (or its rollback) of the tenant is in flight (issue #315): <c>rekey:&lt;shard&gt;</c>. Fences the tenant exactly like a move.</summary>
    public const string RekeyPrefix = "rekey:";

    public static string RekeyMarker(string shard) => RekeyPrefix + shard;

    public static bool IsMarker(string shard) => shard.StartsWith(Prefix, StringComparison.Ordinal) || shard.StartsWith(RekeyPrefix, StringComparison.Ordinal);
}

/// <summary>Sharding off: one database, so every tenant is on <c>primary</c> and nothing is looked up.</summary>
internal sealed class SinglePrimaryShardResolver : ITenantShardResolver
{
    public string Resolve(Guid ledgerTenantId) => LedgerShards.Primary;

    public Task<string> ResolveAsync(Guid ledgerTenantId, CancellationToken ct = default) => Task.FromResult(LedgerShards.Primary);

    public void Invalidate(Guid ledgerTenantId)
    {
    }

    public void InvalidateAll()
    {
    }
}

/// <summary>
/// Directory-backed resolver. The ledger-id to tenant-ref step reuses <see cref="DirectoryTenantRefResolver"/> (immutable once found);
/// the shard assignment is mutable (a tenant move changes it), so it is cached for <see cref="Ttl"/> only and can be invalidated.
/// </summary>
internal sealed class DirectoryTenantShardResolver(
    DirectoryDb directory, DirectoryTenantRefResolver refs, LedgerShards shards, TimeProvider clock, TimeSpan? ttl = null) : ITenantShardResolver
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, (string Shard, DateTimeOffset Expires)> _cache = new();

    public TimeSpan Ttl { get; } = ttl ?? DefaultTtl;

    public string Resolve(Guid ledgerTenantId)
    {
        if (TryCached(ledgerTenantId, out var cached))
        {
            return cached;
        }

        var tenantRef = refs.Resolve(ledgerTenantId);
        var name = LedgerShards.Primary;
        if (tenantRef is { } known)
        {
            using var db = directory.Create();
            name = db.Shards.AsNoTracking().Where(s => s.TenantRef == known).Select(s => s.ShardName).FirstOrDefault() ?? LedgerShards.Primary;
        }

        return Remember(ledgerTenantId, name);
    }

    public async Task<string> ResolveAsync(Guid ledgerTenantId, CancellationToken ct = default)
    {
        if (TryCached(ledgerTenantId, out var cached))
        {
            return cached;
        }

        var tenantRef = await refs.ResolveAsync(ledgerTenantId, ct);
        var name = LedgerShards.Primary;
        if (tenantRef is { } known)
        {
            await using var db = directory.Create();
            name = await db.Shards.AsNoTracking().Where(s => s.TenantRef == known).Select(s => s.ShardName).FirstOrDefaultAsync(ct) ?? LedgerShards.Primary;
        }

        return Remember(ledgerTenantId, name);
    }

    public void Invalidate(Guid ledgerTenantId) => _cache.TryRemove(ledgerTenantId, out _);

    public void InvalidateAll() => _cache.Clear();

    private bool TryCached(Guid ledgerTenantId, out string shard)
    {
        if (_cache.TryGetValue(ledgerTenantId, out var entry) && entry.Expires > clock.GetUtcNow())
        {
            shard = entry.Shard;
            return true;
        }

        shard = string.Empty;
        return false;
    }

    private string Remember(Guid ledgerTenantId, string shard)
    {
        if (TenantMovingException.IsMarker(shard))
        {
            _cache.TryRemove(ledgerTenantId, out _); // never cached: the fence must lift the moment the move ends
            throw new TenantMovingException(ledgerTenantId);
        }

        if (!shards.Contains(shard))
        {
            throw new UnknownShardException(shard); // fail closed, never fall back to primary
        }

        _cache[ledgerTenantId] = (shard, clock.GetUtcNow() + Ttl);
        return shard;
    }
}
