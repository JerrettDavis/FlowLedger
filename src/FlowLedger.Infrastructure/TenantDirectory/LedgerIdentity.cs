using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Which id a tenant's ledger rows carry (issue #315). One rule, used by every caller that used to say "legacy id, else derive":
/// <list type="bullet">
/// <item>re-key state <c>rekeyed</c>: the HMAC derivation of <c>tenant_ref</c>;</item>
/// <item>otherwise (null, or an operation in flight): <c>legacy_tenant_id</c> when there is one, else the derivation (a tenant created after the split never had a legacy id).</item>
/// </list>
/// The other id of a re-keyed tenant is <b>retired</b> and must never resolve or be written under again.
/// </summary>
internal static class LedgerIdentity
{
    public const string Forward = "forward";
    public const string Back = "back";
    public const string Rekeyed = "rekeyed";

    public static bool InFlight(DirectoryTenantRecord t) => t.LedgerRekeyState is Forward or Back;

    /// <summary>The id the tenant's ledger rows carry right now (before a forward re-key finishes, and after a rollback finishes, that is the legacy id).</summary>
    public static Guid Current(DirectoryTenantRecord t, ILedgerTenantIdDeriver deriver) =>
        t.LedgerRekeyState == Rekeyed || t.LegacyTenantId is null ? deriver.Derive(t.TenantRef) : t.LegacyTenantId.Value;

    /// <summary>The id the ledger does <b>not</b> use at the moment (null when the tenant only ever had one id). While an operation is in flight both ids are unsafe: see <see cref="Blocked"/>.</summary>
    public static Guid? Other(DirectoryTenantRecord t, ILedgerTenantIdDeriver deriver) =>
        t.LegacyTenantId is null ? null : t.LedgerRekeyState == Rekeyed ? t.LegacyTenantId : deriver.Derive(t.TenantRef);

    /// <summary>Ids a request, job or tool must be refused under: the unused id of a tenant with two, and both ids while an operation is in flight.</summary>
    public static IEnumerable<Guid> Blocked(DirectoryTenantRecord t, ILedgerTenantIdDeriver deriver)
    {
        if (t.LegacyTenantId is null)
        {
            yield break;
        }

        if (InFlight(t))
        {
            yield return t.LegacyTenantId.Value;
            yield return deriver.Derive(t.TenantRef);
            yield break;
        }

        if (Other(t, deriver) is { } other)
        {
            yield return other;
        }
    }
}

/// <summary>
/// One cached view of the directory's ledger identities (issue #315), read atomically so its two answers can never disagree:
/// <list type="bullet">
/// <item><see cref="IsBlocked"/>, the fail-closed check for a request carrying a tenant id: a stale session or signed header naming the id a re-keyed tenant used to
/// have must not read an empty tenant or write orphan rows under it;</item>
/// <item><see cref="SaltFor"/>, the HKDF salt of the tenant's blind fingerprints. Stored fingerprints are one way hashes keyed with the tenant id, so after a re-key they cannot
/// be recomputed; the id they were hashed with (<see cref="DirectoryTenantRecord.LedgerIndexSalt"/>) follows the tenant. A tenant that was never re-keyed has no salt
/// and uses its own id, byte for byte as before.</item>
/// </list>
/// Because one snapshot answers both, an id is never allowed through before its salt is known. Cached for <see cref="Ttl"/> (the shard-cache bound). Registered whenever the
/// directory is on; with no re-keyed tenant the blocked set is empty and every salt is the tenant's own id.
/// </summary>
internal sealed class LedgerIdentityCache(DirectoryDb directory, ILedgerTenantIdDeriver deriver, TimeProvider clock) : Encryption.IIndexSaltSource
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private (HashSet<Guid> Blocked, Dictionary<Guid, Guid> Salts) _view = ([], []);
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    public bool IsBlocked(Guid ledgerTenantId) => View().Blocked.Contains(ledgerTenantId);

    public Guid SaltFor(Guid ledgerTenantId) => View().Salts.TryGetValue(ledgerTenantId, out var salt) ? salt : ledgerTenantId;

    /// <summary>Drops the cached view (the tool that changed a tenant's state, tests).</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            _expires = DateTimeOffset.MinValue;
        }
    }

    private (HashSet<Guid> Blocked, Dictionary<Guid, Guid> Salts) View()
    {
        lock (_gate)
        {
            if (_expires > clock.GetUtcNow())
            {
                return _view;
            }

            using var db = directory.Create();
            var rows = db.Set<DirectoryTenantRecord>().AsNoTracking().Where(t => t.LegacyTenantId != null || t.LedgerIndexSalt != null).ToList();
            _view = (
                [.. rows.SelectMany(t => LedgerIdentity.Blocked(t, deriver))],
                rows.Where(t => t.LedgerIndexSalt != null).ToDictionary(t => LedgerIdentity.Current(t, deriver), t => t.LedgerIndexSalt!.Value));
            _expires = clock.GetUtcNow() + Ttl;
            return _view;
        }
    }
}

/// <summary>Maps a re-keyed tenant's current (derived) ledger id to the legacy id its raw archive folders still use (#347). Empty for any other id.</summary>
internal sealed class DirectoryRetiredLedgerIds(DirectoryDb directory, ILedgerTenantIdDeriver deriver) : FlowLedger.Infrastructure.HostStores.IRetiredLedgerIds
{
    public async Task<IReadOnlyList<Guid>> ForAsync(Guid currentLedgerTenantId, CancellationToken ct = default)
    {
        await using var db = directory.Create();
        var rows = await db.Set<DirectoryTenantRecord>().AsNoTracking()
            .Where(t => t.LegacyTenantId != null && t.LedgerRekeyState == LedgerIdentity.Rekeyed).ToListAsync(ct);
        return [.. rows.Where(t => deriver.Derive(t.TenantRef) == currentLedgerTenantId).Select(t => t.LegacyTenantId!.Value)];
    }
}
