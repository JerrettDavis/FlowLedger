using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Maps the ledger tenant id a request runs as to its directory <c>tenant_ref</c> (ADR 0023 / 0024). A tenant that predates the split is
/// found by its legacy id; after the ledger re-key (issue #315) the id is the HMAC derivation of the ref, which cannot be reversed, so the (small)
/// tenant table is scanned and every ref is derived. A re-key retires the old id (see <see cref="LedgerIdentity"/>), so found mappings are cached for a short TTL only; misses are cached briefly so
/// an unknown id cannot turn each request into a full scan.
/// </summary>
internal sealed class DirectoryTenantRefResolver(DirectoryDb directory, ILedgerTenantIdDeriver deriver, TimeProvider clock)
{
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(60);

    /// <summary>A found mapping can stop being valid (issue #315: a re-key retires the old ledger id), so it is cached only as long as a shard assignment is.</summary>
    private static readonly TimeSpan FoundTtl = LedgerIdentityCache.Ttl;

    private readonly ConcurrentDictionary<Guid, (Guid Ref, DateTimeOffset Expires)> _found = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _missUntil = new();

    public Guid? Resolve(Guid ledgerTenantId)
    {
        if (TryCached(ledgerTenantId, out var cached))
        {
            return cached;
        }

        using var db = directory.Create();
        var byLegacy = db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefault(t => t.LegacyTenantId == ledgerTenantId);
        if (byLegacy is not null)
        {
            // The legacy id only names the tenant while the ledger still uses it; after a re-key it is retired and must not resolve.
            return LedgerIdentity.Current(byLegacy, deriver) == ledgerTenantId ? Remember(ledgerTenantId, byLegacy.TenantRef) : Miss(ledgerTenantId);
        }

        foreach (var record in db.Set<DirectoryTenantRecord>().AsNoTracking().AsEnumerable())
        {
            if (LedgerIdentity.Current(record, deriver) == ledgerTenantId)
            {
                return Remember(ledgerTenantId, record.TenantRef);
            }
        }

        return Miss(ledgerTenantId);
    }

    public async Task<Guid?> ResolveAsync(Guid ledgerTenantId, CancellationToken ct)
    {
        if (TryCached(ledgerTenantId, out var cached))
        {
            return cached;
        }

        await using var db = directory.Create();
        var byLegacy = await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.LegacyTenantId == ledgerTenantId, ct);
        if (byLegacy is not null)
        {
            return LedgerIdentity.Current(byLegacy, deriver) == ledgerTenantId ? Remember(ledgerTenantId, byLegacy.TenantRef) : Miss(ledgerTenantId);
        }

        await foreach (var record in db.Set<DirectoryTenantRecord>().AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
        {
            if (LedgerIdentity.Current(record, deriver) == ledgerTenantId)
            {
                return Remember(ledgerTenantId, record.TenantRef);
            }
        }

        return Miss(ledgerTenantId);
    }

    private bool TryCached(Guid ledgerTenantId, out Guid? tenantRef)
    {
        if (_found.TryGetValue(ledgerTenantId, out var known) && known.Expires > clock.GetUtcNow())
        {
            tenantRef = known.Ref;
            return true;
        }

        if (_missUntil.TryGetValue(ledgerTenantId, out var until) && until > clock.GetUtcNow())
        {
            tenantRef = null;
            return true;
        }

        tenantRef = null;
        return false;
    }

    private Guid Remember(Guid ledgerTenantId, Guid tenantRef)
    {
        _found[ledgerTenantId] = (tenantRef, clock.GetUtcNow() + FoundTtl);
        _missUntil.TryRemove(ledgerTenantId, out _);
        return tenantRef;
    }

    private Guid? Miss(Guid ledgerTenantId)
    {
        _found.TryRemove(ledgerTenantId, out _);
        _missUntil[ledgerTenantId] = clock.GetUtcNow() + MissTtl;
        return null;
    }
}
