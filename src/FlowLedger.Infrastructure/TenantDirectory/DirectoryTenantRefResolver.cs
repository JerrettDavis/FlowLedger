using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Maps the ledger tenant id a request runs as to its directory <c>tenant_ref</c> (ADR 0023 / 0024). A tenant that predates the split is
/// found by its legacy id; after the ledger re-key the id is the HMAC derivation of the ref, which cannot be reversed, so the (small)
/// tenant table is scanned once and every ref is derived. Found mappings are immutable and cached for good; misses are cached briefly so
/// an unknown id cannot turn each request into a full scan.
/// </summary>
internal sealed class DirectoryTenantRefResolver(DirectoryDb directory, ILedgerTenantIdDeriver deriver, TimeProvider clock)
{
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, Guid> _found = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _missUntil = new();

    public Guid? Resolve(Guid ledgerTenantId)
    {
        if (TryCached(ledgerTenantId, out var cached))
        {
            return cached;
        }

        using var db = directory.Create();
        var byLegacy = db.Set<DirectoryTenantRecord>().AsNoTracking().Where(t => t.LegacyTenantId == ledgerTenantId).Select(t => (Guid?)t.TenantRef).FirstOrDefault();
        if (byLegacy is { } legacyRef)
        {
            return Remember(ledgerTenantId, legacyRef);
        }

        foreach (var tenantRef in db.Set<DirectoryTenantRecord>().AsNoTracking().Select(t => t.TenantRef).AsEnumerable())
        {
            if (deriver.Derive(tenantRef) == ledgerTenantId)
            {
                return Remember(ledgerTenantId, tenantRef);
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
        var byLegacy = await db.Set<DirectoryTenantRecord>().AsNoTracking().Where(t => t.LegacyTenantId == ledgerTenantId).Select(t => (Guid?)t.TenantRef).FirstOrDefaultAsync(ct);
        if (byLegacy is { } legacyRef)
        {
            return Remember(ledgerTenantId, legacyRef);
        }

        await foreach (var tenantRef in db.Set<DirectoryTenantRecord>().AsNoTracking().Select(t => t.TenantRef).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (deriver.Derive(tenantRef) == ledgerTenantId)
            {
                return Remember(ledgerTenantId, tenantRef);
            }
        }

        return Miss(ledgerTenantId);
    }

    private bool TryCached(Guid ledgerTenantId, out Guid? tenantRef)
    {
        if (_found.TryGetValue(ledgerTenantId, out var known))
        {
            tenantRef = known;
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
        _found[ledgerTenantId] = tenantRef;
        _missUntil.TryRemove(ledgerTenantId, out _);
        return tenantRef;
    }

    private Guid? Miss(Guid ledgerTenantId)
    {
        _missUntil[ledgerTenantId] = clock.GetUtcNow() + MissTtl;
        return null;
    }
}
