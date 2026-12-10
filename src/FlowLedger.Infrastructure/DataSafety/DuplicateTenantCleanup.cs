using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.DataSafety;

/// <summary>One tenant as the operator needs to see it to decide which is the real household. Emails are shown to the operator only (CLI stdout).</summary>
internal sealed record TenantProfile(
    Guid Id, string Status, DateTimeOffset CreatedUtc, int Logins, IReadOnlyList<string> Emails, DateTimeOffset? LastLoginUtc, int Accounts, int Transactions, bool IsHousehold);

/// <summary>Two tenants whose transaction content overlaps. <see cref="Coverage"/> is matched rows over the smaller tenant's rows.</summary>
internal sealed record MirrorPair(Guid TenantA, Guid TenantB, int RowsA, int RowsB, int Matched)
{
    public double Coverage => Math.Min(RowsA, RowsB) == 0 ? 0 : (double)Matched / Math.Min(RowsA, RowsB);
}

/// <summary>What detection found. <see cref="Recommended"/> is a suggestion only: removal still needs the operator to name the tenant and echo the token.</summary>
internal sealed record DuplicateTenantReport(IReadOnlyList<TenantProfile> Tenants, IReadOnlyList<MirrorPair> Pairs, Guid? Recommended, string Reasoning)
{
    /// <summary>Tenants on either side of a high-overlap pair (the operator decides which side is removed).</summary>
    public IReadOnlySet<Guid> Candidates => Pairs.SelectMany(p => new[] { p.TenantA, p.TenantB }).ToHashSet();
}

/// <summary>Port: read-only facts about tenants (Infrastructure reads Postgres; tests fake it).</summary>
internal interface IDuplicateTenantSource
{
    Task<IReadOnlyList<TenantProfile>> ProfilesAsync(CancellationToken ct);

    /// <summary>Per tenant, a multiset of plaintext transaction content keys (never an encrypted column).</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>> ContentAsync(CancellationToken ct);
}

/// <summary>Port: the newest backup run, for the "verified recent backup" gate, and a way to take one.</summary>
internal interface IBackupEvidence
{
    Task<BackupRunResult?> LatestAsync(CancellationToken ct);

    /// <summary>Runs a verified snapshot and restore drill now (the same code as <c>POST /api/data/backup-now</c>).</summary>
    Task<BackupRunResult> RunAsync(CancellationToken ct);
}

/// <summary>Why a removal was not performed. Nothing was changed.</summary>
internal sealed class DuplicateCleanupRefusedException(string message) : InvalidOperationException(message);

/// <summary>The result of <see cref="DuplicateTenantCleanup.RemoveAsync"/>. <see cref="Executed"/> false means a preview: nothing was changed.</summary>
internal sealed record DuplicateRemovalOutcome(Guid TenantId, bool Executed, string ConfirmationToken, DuplicateTenantReport Report, TenantErasureResult? Erasure, int? TransactionsRemaining);

/// <summary>
/// ADR 0014 cleanup (issue #338 c): the second household tenant that mirrors ~735 rows of the first. Detects the mirror by comparing the plaintext content of each
/// tenant's transactions, takes (or demands) a verified snapshot, and removes a tenant only after the operator names it and echoes a token tied to it. The household
/// tenant can never be removed, and only a tenant that detection still flags as part of a mirrored pair is accepted, so a wrong or stale id is refused.
/// </summary>
internal sealed class DuplicateTenantCleanup(IDuplicateTenantSource source, ITenantErasure erasure, IBackupEvidence backups, TimeProvider clock)
{
    public const double MirrorThreshold = 0.9;
    public const string TokenPrefix = "remove-";
    public static readonly TimeSpan DefaultMaxBackupAge = TimeSpan.FromMinutes(60);

    public static string ConfirmationTokenFor(Guid tenantId) => TokenPrefix + tenantId.ToString("N")[..12];

    public async Task<DuplicateTenantReport> DetectAsync(CancellationToken ct)
    {
        var profiles = await source.ProfilesAsync(ct);
        var content = await source.ContentAsync(ct);
        var pairs = Pairs(content);
        var (recommended, reasoning) = Recommend(pairs, profiles);
        return new DuplicateTenantReport(profiles, pairs, recommended, reasoning);
    }

    /// <summary>Multiset intersection of every tenant pair; only pairs at or above <see cref="MirrorThreshold"/> are returned.</summary>
    public static IReadOnlyList<MirrorPair> Pairs(IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>> content)
    {
        var ids = content.Keys.Order().ToList();
        var result = new List<MirrorPair>();
        for (var i = 0; i < ids.Count; i++)
        {
            for (var j = i + 1; j < ids.Count; j++)
            {
                var a = content[ids[i]];
                var b = content[ids[j]];
                var matched = a.Where(kv => b.ContainsKey(kv.Key)).Sum(kv => Math.Min(kv.Value, b[kv.Key]));
                var pair = new MirrorPair(ids[i], ids[j], a.Values.Sum(), b.Values.Sum(), matched);
                if (pair.Coverage >= MirrorThreshold)
                {
                    result.Add(pair);
                }
            }
        }

        return result;
    }

    private static (Guid? Recommended, string Reasoning) Recommend(IReadOnlyList<MirrorPair> pairs, IReadOnlyList<TenantProfile> profiles)
    {
        if (pairs.Count == 0)
        {
            return (null, "No two tenants share enough transaction content to be a mirror. Nothing to remove.");
        }

        if (pairs.Count > 1)
        {
            return (null, "More than one pair of tenants overlaps. Review the pairs and decide by hand; no recommendation is made.");
        }

        var pair = pairs[0];
        var a = profiles.FirstOrDefault(p => p.Id == pair.TenantA);
        var b = profiles.FirstOrDefault(p => p.Id == pair.TenantB);
        if (a is null || b is null)
        {
            return (null, "A tenant of the pair is not in the registry. Decide by hand.");
        }

        if (a.IsHousehold != b.IsHousehold)
        {
            var household = a.IsHousehold ? a : b;
            var mirror = a.IsHousehold ? b : a;
            return (mirror.Id, $"{household.Id:D} is the configured household tenant and cannot be removed; {mirror.Id:D} mirrors it.");
        }

        return (null, a.IsHousehold
            ? "Both tenants look like the household. Fix Api:TenantId / Tenancy:LegacyTenantId first; nothing is recommended."
            : "Neither tenant is the configured household tenant. Compare the logins and data shown and name the one to remove yourself.");
    }

    /// <summary>Takes a verified snapshot and restore drill now (the same code as <c>backup-now</c>).</summary>
    public Task<BackupRunResult> SnapshotAsync(CancellationToken ct) => backups.RunAsync(ct);

    /// <summary>The newest backup run, for showing the "verified recent backup" gate before the operator asks to remove anything.</summary>
    public Task<BackupRunResult?> LatestBackupAsync(CancellationToken ct) => backups.LatestAsync(ct);

    /// <summary>
    /// Removes one tenant. Without the right <paramref name="token"/> nothing changes and the preview carries the token to echo. Refuses (throws) when the tenant is the
    /// household, is not part of a detected mirrored pair, or no verified restore-drilled backup newer than <paramref name="maxBackupAge"/> exists.
    /// </summary>
    public async Task<DuplicateRemovalOutcome> RemoveAsync(Guid tenantId, string? token, TimeSpan maxBackupAge, CancellationToken ct)
    {
        if (erasure.RefusalFor(tenantId) is { } refusal)
        {
            throw new DuplicateCleanupRefusedException(refusal);
        }

        var report = await DetectAsync(ct);
        if (!report.Candidates.Contains(tenantId))
        {
            throw new DuplicateCleanupRefusedException($"Tenant {tenantId:D} is not part of a detected mirrored pair (content overlap below {MirrorThreshold:P0}). Only a detected mirror can be removed here.");
        }

        var profile = report.Tenants.FirstOrDefault(t => t.Id == tenantId);
        if (profile is null || string.Equals(profile.Status, "deleted", StringComparison.OrdinalIgnoreCase))
        {
            throw new DuplicateCleanupRefusedException($"Tenant {tenantId:D} is not an existing, undeleted tenant.");
        }

        var expected = ConfirmationTokenFor(tenantId);
        if (!string.Equals(token, expected, StringComparison.Ordinal))
        {
            return new DuplicateRemovalOutcome(tenantId, false, expected, report, null, null);
        }

        var last = await backups.LatestAsync(ct);
        if (last is not { Ok: true, DrillOk: true } || clock.GetUtcNow() - last.FinishedUtc > maxBackupAge)
        {
            throw new DuplicateCleanupRefusedException(
                $"No verified backup (snapshot plus passing restore drill) finished within the last {maxBackupAge.TotalMinutes:0} minutes. Run --duplicate-tenant-cleanup --snapshot first, and keep that dump until you are certain.");
        }

        var result = await erasure.EraseAsync(tenantId, ct);
        var after = await source.ContentAsync(ct);
        var remaining = after.TryGetValue(tenantId, out var left) ? left.Values.Sum() : 0;
        return new DuplicateRemovalOutcome(tenantId, true, expected, report, result, remaining);
    }
}

/// <summary>Reads Postgres through <see cref="HostDb"/>. Content keys use only plaintext columns, so detection works whatever column encryption is on.</summary>
internal sealed class PostgresDuplicateTenantSource(HostDb ledger, ITenantErasure erasure) : IDuplicateTenantSource
{
    public async Task<IReadOnlyList<TenantProfile>> ProfilesAsync(CancellationToken ct)
    {
        await using var db = ledger.Create();
        var tenants = await db.Tenants.AsNoTracking().OrderBy(t => t.CreatedUtc).ThenBy(t => t.Id).ToListAsync(ct);
        var logins = (await db.AppUsers.AsNoTracking().ToListAsync(ct)).ToLookup(u => u.HomeTenantId);
        // HostDb contexts carry no row-level-security interceptor, so under the runtime role (RLS forced) the counts below would read 0 for every tenant and the
        // operator would pick the household from a list that shows no data. Scope this one read-only transaction to all tenants, as ContentAsync does.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('app.unscoped', 'on', true)", ct);
        var counts = await db.Database.SqlQueryRaw<TenantCount>(
            "SELECT t.id AS \"Id\", (SELECT count(*) FROM accounts a WHERE a.tenant_id = t.id)::int AS \"Accounts\", (SELECT count(*) FROM transactions x WHERE x.tenant_id = t.id)::int AS \"Transactions\" FROM tenants t")
            .ToListAsync(ct);
        await tx.RollbackAsync(ct);
        var byId = counts.ToDictionary(c => c.Id);
        return [.. tenants.Select(t =>
        {
            var users = logins[t.Id].ToList();
            var c = byId.GetValueOrDefault(t.Id);
            return new TenantProfile(
                t.Id, t.Status, t.CreatedUtc, users.Count,
                [.. users.Select(u => string.IsNullOrWhiteSpace(u.Email) ? $"{u.Issuer}:{u.Subject}" : u.Email).Distinct(StringComparer.OrdinalIgnoreCase)],
                users.Count == 0 ? null : users.Max(u => u.LastLoginUtc), c?.Accounts ?? 0, c?.Transactions ?? 0, erasure.RefusalFor(t.Id) is not null);
        })];
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>> ContentAsync(CancellationToken ct)
    {
        await using var db = ledger.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Harmless when row-level security is off; with it on this is the owner-role escape hatch the pre-flight SQL uses.
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('app.unscoped', 'on', true)", ct);
        var rows = await db.Database.SqlQueryRaw<ContentRow>(
            "SELECT tenant_id AS \"TenantId\", concat_ws('|', effective_date::text, coalesce(posted_date::text, ''), amount::text, currency::text, direction::text, source::text) AS \"Key\", count(*)::int AS \"N\" " +
            "FROM transactions GROUP BY tenant_id, effective_date, posted_date, amount, currency, direction, source")
            .ToListAsync(ct);
        await tx.RollbackAsync(ct);
        return rows.GroupBy(r => r.TenantId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyDictionary<string, int>)g.GroupBy(r => r.Key).ToDictionary(k => k.Key, k => k.Sum(r => r.N), StringComparer.Ordinal));
    }

    internal sealed record TenantCount(Guid Id, int Accounts, int Transactions);

    internal sealed record ContentRow(Guid TenantId, string Key, int N);
}

/// <summary>The real backup store and runner behind <see cref="IBackupEvidence"/>.</summary>
internal sealed class RunnerBackupEvidence(BackupRunStore store, BackupRunner runner) : IBackupEvidence
{
    public async Task<BackupRunResult?> LatestAsync(CancellationToken ct)
    {
        var runs = await store.RecentAsync(1, ct);
        return runs.Count > 0 ? runs[0] : null;
    }

    public Task<BackupRunResult> RunAsync(CancellationToken ct) => runner.RunAsync(ct);
}
