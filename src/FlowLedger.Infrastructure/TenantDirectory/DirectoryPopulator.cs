using System.Security.Cryptography;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>What a population run found and did. In a dry run the "created" counts are what a real run would add.</summary>
internal sealed record DirectoryPopulationReport(
    bool DryRun,
    int LedgerTenants,
    int TenantsCreated,
    int TenantsAlreadyPresent,
    int LedgerLogins,
    int LoginsCreated,
    int LoginsAlreadyPresent,
    int ImpliedTenantsCreated);

/// <summary>
/// Populates the directory from the ledger's existing <c>app_users</c> and <c>tenants</c> (ADR 0023 P2). Read-only on the ledger: it
/// never alters ledger data, and the ledger tenant ids stay as they are until the later re-key phase. Idempotent (a tenant is matched
/// by its legacy id, a login by issuer + subject, so a re-run adds nothing) and resumable (work is committed in batches, so an
/// interrupted run simply continues where it stopped). <c>dryRun</c> reads both stores and writes nothing.
/// </summary>
internal sealed class DirectoryPopulator(HostDb ledger, DirectoryDb directory, TimeProvider clock)
{
    public const int DefaultBatchSize = 500;
    private bool _schemaReady = true;
    private readonly HashSet<Guid> _wouldCreate = [];

    public async Task<DirectoryPopulationReport> RunAsync(bool dryRun, int batchSize = DefaultBatchSize, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        var counts = new Counts();
        await using (var probe = directory.Create())
        {
            if (dryRun)
            {
                // A dry run must not create the schema: when it is missing the directory is simply treated as empty.
                _schemaReady = (await probe.Database.GetAppliedMigrationsAsync(ct)).Any();
            }
            else
            {
                await probe.Database.MigrateAsync(ct);
            }
        }

        await PopulateTenantsAsync(dryRun, batchSize, counts, ct);
        await PopulateLoginsAsync(dryRun, batchSize, counts, ct);
        return new DirectoryPopulationReport(
            dryRun, counts.LedgerTenants, counts.TenantsCreated, counts.TenantsPresent,
            counts.LedgerLogins, counts.LoginsCreated, counts.LoginsPresent, counts.Implied);
    }

    private async Task PopulateTenantsAsync(bool dryRun, int batchSize, Counts counts, CancellationToken ct)
    {
        var last = Guid.Empty;
        while (true)
        {
            List<LedgerTenant> page;
            await using (var src = ledger.Create())
            {
                page = await src.Tenants.AsNoTracking().Where(t => t.Id.CompareTo(last) > 0).OrderBy(t => t.Id).Take(batchSize)
                    .Select(t => new LedgerTenant(t.Id, t.Status, t.CreatedUtc)).ToListAsync(ct);
            }

            if (page.Count == 0)
            {
                return;
            }

            last = page[^1].Id;
            counts.LedgerTenants += page.Count;
            await using var dst = directory.Create();
            var ids = page.Select(p => p.Id).ToList();
            var existing = _schemaReady
                ? (await dst.Tenants.AsNoTracking().Where(t => t.LegacyTenantId != null && ids.Contains(t.LegacyTenantId.Value))
                    .Select(t => t.LegacyTenantId!.Value).ToListAsync(ct)).ToHashSet()
                : [];
            foreach (var tenant in page)
            {
                if (existing.Contains(tenant.Id))
                {
                    counts.TenantsPresent++;
                    continue;
                }

                counts.TenantsCreated++;
                if (dryRun)
                {
                    _wouldCreate.Add(tenant.Id);
                }
                else
                {
                    AddTenant(dst, tenant.Id, tenant.Status, tenant.CreatedUtc);
                }
            }

            if (!dryRun)
            {
                await dst.SaveChangesAsync(ct);
            }
        }
    }

    private async Task PopulateLoginsAsync(bool dryRun, int batchSize, Counts counts, CancellationToken ct)
    {
        var last = Guid.Empty;
        var implied = new HashSet<Guid>();
        while (true)
        {
            List<LedgerLogin> page;
            await using (var src = ledger.Create())
            {
                page = await src.AppUsers.AsNoTracking().Where(u => u.Id.CompareTo(last) > 0).OrderBy(u => u.Id).Take(batchSize)
                    .Select(u => new LedgerLogin(u.Id, u.Issuer, u.Subject, u.Email, u.DisplayName, u.EmailVerified, u.HomeTenantId, u.CreatedUtc)).ToListAsync(ct);
            }

            if (page.Count == 0)
            {
                return;
            }

            last = page[^1].Id;
            counts.LedgerLogins += page.Count;
            await using var dst = directory.Create();
            var tenantIds = page.Select(p => p.HomeTenantId).Distinct().ToList();
            var refs = _schemaReady
                ? await dst.Tenants.AsNoTracking().Where(t => t.LegacyTenantId != null && tenantIds.Contains(t.LegacyTenantId.Value))
                    .ToDictionaryAsync(t => t.LegacyTenantId!.Value, t => t.TenantRef, ct)
                : [];
            var issuers = page.Select(p => p.Issuer).Distinct().ToList();
            var present = _schemaReady
                ? (await dst.Logins.AsNoTracking().Where(l => issuers.Contains(l.Issuer)).Select(l => new { l.Issuer, l.Subject }).ToListAsync(ct))
                    .Select(l => (l.Issuer, l.Subject)).ToHashSet()
                : [];

            foreach (var login in page)
            {
                if (present.Contains((login.Issuer, login.Subject)))
                {
                    counts.LoginsPresent++;
                    continue;
                }

                counts.LoginsCreated++;
                if (!refs.TryGetValue(login.HomeTenantId, out var tenantRef))
                {
                    if (dryRun && _wouldCreate.Contains(login.HomeTenantId))
                    {
                        continue;
                    }

                    // A login whose home tenant has no registry row (an orphan): give it a directory tenant so the link is not lost.
                    if (implied.Add(login.HomeTenantId))
                    {
                        counts.Implied++;
                    }

                    if (dryRun)
                    {
                        continue;
                    }

                    tenantRef = AddTenant(dst, login.HomeTenantId, "active", login.CreatedUtc);
                    refs[login.HomeTenantId] = tenantRef;
                }

                if (!dryRun)
                {
                    dst.Logins.Add(new DirectoryLoginRecord
                    {
                        Id = Guid.NewGuid(),
                        Issuer = login.Issuer,
                        Subject = login.Subject,
                        Email = login.Email,
                        DisplayName = login.DisplayName,
                        EmailVerified = login.EmailVerified,
                        TenantRef = tenantRef,
                        LegacyUserId = login.Id,
                        CreatedUtc = login.CreatedUtc,
                    });
                }
            }

            if (!dryRun)
            {
                await dst.SaveChangesAsync(ct);
            }
        }
    }

    private Guid AddTenant(DirectoryDbContext db, Guid legacyId, string status, DateTimeOffset created)
    {
        var tenantRef = new Guid(RandomNumberGenerator.GetBytes(16));
        db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = legacyId, Status = status, CreatedUtc = created });
        db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = DirectoryShardRecord.DefaultShard, AssignedUtc = clock.GetUtcNow() });
        return tenantRef;
    }

    private sealed class Counts
    {
        public int LedgerTenants;
        public int TenantsCreated;
        public int TenantsPresent;
        public int LedgerLogins;
        public int LoginsCreated;
        public int LoginsPresent;
        public int Implied;
    }

    private sealed record LedgerTenant(Guid Id, string Status, DateTimeOffset CreatedUtc);

    private sealed record LedgerLogin(Guid Id, string Issuer, string Subject, string? Email, string? DisplayName, bool EmailVerified, Guid HomeTenantId, DateTimeOffset CreatedUtc);
}
