using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// ADR 0023 P4 follow-up against real Postgres: the fingerprint backfill and verify (dry run, idempotence, resume, collisions, tombstones, tenant
/// isolation) and the dual lookup that keeps import dedupe, tombstones and the guard correct while clear and blind rows coexist.
/// </summary>
[Collection("Integration")]
public sealed class BlindFingerprintIntegrationTests : IAsyncLifetime
{
    private static EncryptedColumnGroups GuardGroups => ColumnEncryptionRig.FromEnvironment()?.Groups ?? EncryptedColumnGroups.Core;

    /// <summary>The blind-fingerprint findings of the guard; the text-flag findings (clear fingerprints seeded on purpose here) are the text tests' business.</summary>
    private static async Task<IReadOnlyList<string>> FindBlindFindingsAsync(NpgsqlDataSource source, BlindFingerprintMode mode) =>
        [.. (await ProtectionStateGuard.FindAsync(source, GuardGroups, mode, default)).Where(f => !f.Contains(ColumnEncryptionSettings.TransactionTextKey, StringComparison.Ordinal))];

    private readonly IntegrationTestFixture _fixture;
    private readonly BlindFingerprintRig _rig = new();

    public BlindFingerprintIntegrationTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static AccountId AccountOf(Account a) => a.AccountId;

    private async Task<(Account Account, List<Transaction> Rows)> SeedAsync(TestTenantContext tenant, params string?[] fingerprints)
    {
        await using var db = _fixture.CreateDbContext(tenant);
        var account = Account.Create(TenantId.From(tenant.TenantId), "Checking", AccountType.Checking, new Money(0m, Currency.Usd), TestClock.Provider);
        db.Accounts.Add(account);
        var rows = new List<Transaction>();
        var day = new DateOnly(2026, 1, 1);
        foreach (var fp in fingerprints)
        {
            var tx = Transaction.RecordActual(
                TenantId.From(tenant.TenantId), AccountOf(account), new Money(5m, Currency.Usd), TransactionDirection.Debit, "Row " + rows.Count,
                effectiveDate: day.AddDays(rows.Count), postedDate: day.AddDays(rows.Count), source: TransactionSource.CsvImport,
                fingerprint: fp is null ? null : TransactionFingerprint.FromStored(fp), time: TestClock.Provider);
            rows.Add(tx);
        }

        db.Transactions.AddRange(rows);
        await db.SaveChangesAsync();
        return (account, rows);
    }

    private async Task<string?> RawFingerprintAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT fingerprint FROM transactions WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private async Task ExecAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private BlindFingerprintBackfill NewBackfill(BlindFingerprintRig? rig = null, IAuditLog? audit = null) =>
        new(NpgsqlDataSource.Create(_fixture.ConnectionString), (rig ?? _rig).Indexer, audit, TimeProvider.System);

    private static string Clear(AccountId account, string description, string? providerId = null) =>
        TransactionFingerprint.FromRawDescription(account, new DateOnly(2026, 1, 1), 5m, description, providerId).Value;

    [DockerFact]
    public async Task Dry_run_counts_clear_rows_writes_nothing_and_creates_no_key()
    {
        var tenant = TestTenantContext.New();
        var (account, rows) = await SeedAsync(tenant, "ACC|2026-01-01|5.0000|COFFEE", "pid:abc|ACC", null);
        var fresh = new BlindFingerprintRig();

        var report = await NewBackfill(fresh).RunAsync(dryRun: true);

        report.Single(r => r.Table == "transactions").Found.Should().Be(2, "the row with no fingerprint is not a candidate");
        report.Sum(r => r.Rewritten).Should().Be(0);
        fresh.Store.GetKeys(tenant.TenantId).Should().BeEmpty("a dry run computes no hash, and a hash is what creates a tenant's first key");
        (await RawFingerprintAsync(rows[0].Id)).Should().Be("ACC|2026-01-01|5.0000|COFFEE");
        _ = account;
    }

    [DockerFact]
    public async Task Backfill_rewrites_clear_fingerprints_and_tombstones_to_the_blind_form_and_is_idempotent()
    {
        var tenant = TestTenantContext.New();
        var probe = Guid.NewGuid();
        var (account, rows) = await SeedAsync(tenant, null, null, null);
        var clear = new[] { Clear(AccountOf(account), "Coffee Shop"), Clear(AccountOf(account), "Coffee Shop", providerId: "ofx:AbC"), Clear(AccountOf(account), "Tea") + "|1" };
        for (var i = 0; i < 3; i++)
        {
            await ExecAsync("UPDATE transactions SET fingerprint = @f WHERE id = @id", ("f", clear[i]), ("id", rows[i].Id));
        }

        await ExecAsync(
            "INSERT INTO merged_transactions (tenant_id, duplicate_id, survivor_id, fingerprint, auto, reason, snapshot) VALUES (@t, @d, @s, @f, false, 'r', '{}')",
            ("t", tenant.TenantId), ("d", probe), ("s", rows[0].Id), ("f", clear[0]));

        var first = await NewBackfill().RunAsync(dryRun: false, batchSize: 2);

        first.Single(r => r.Table == "transactions").Rewritten.Should().Be(3);
        first.Single(r => r.Table == "merged_transactions").Rewritten.Should().Be(1);
        first.Sum(r => r.Collisions).Should().Be(0);
        var stored = new[] { await RawFingerprintAsync(rows[0].Id), await RawFingerprintAsync(rows[1].Id), await RawFingerprintAsync(rows[2].Id) };
        stored[0].Should().Be(BlindFingerprint.Of(_rig.Indexer, tenant.TenantId, clear[0]));
        stored[1].Should().StartWith("b1p:", "the provider anchoring survives, duplicate detection relies on it");
        stored[2].Should().StartWith("b1:").And.NotContain("TEA");

        var second = await NewBackfill().RunAsync(dryRun: false);
        second.Sum(r => r.Found).Should().Be(0, "a blind row is never selected again");
        (await RawFingerprintAsync(rows[0].Id)).Should().Be(stored[0]);

        var verify = await NewBackfill().VerifyAsync();
        verify.Single(r => r.Table == "transactions").Should().Match<FingerprintProgress>(r => r.Found == 0 && r.Blind == 3);
        verify.Single(r => r.Table == "merged_transactions").Blind.Should().Be(1);
    }

    [DockerFact]
    public async Task Backfill_uses_one_key_per_tenant_so_the_same_clear_text_never_matches_across_tenants()
    {
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var same = "SAME|FINGERPRINT";
        var (_, ra) = await SeedAsync(ta, same);
        var (_, rb) = await SeedAsync(tb, same);

        await NewBackfill().RunAsync(dryRun: false);

        var a = await RawFingerprintAsync(ra[0].Id);
        var b = await RawFingerprintAsync(rb[0].Id);
        a.Should().StartWith("b1:");
        b.Should().NotBe(a);
        _rig.Store.GetKeys(ta.TenantId).Should().HaveCount(1);
        _rig.Store.GetKeys(tb.TenantId).Should().HaveCount(1);
    }

    [DockerFact]
    public async Task Backfill_can_be_limited_to_one_tenant()
    {
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var (_, ra) = await SeedAsync(ta, "CLEAR|A");
        var (_, rb) = await SeedAsync(tb, "CLEAR|B");

        await NewBackfill().RunAsync(dryRun: false, onlyTenant: tb.TenantId);

        (await RawFingerprintAsync(ra[0].Id)).Should().Be("CLEAR|A");
        (await RawFingerprintAsync(rb[0].Id)).Should().StartWith("b1:");
        _rig.Store.GetKeys(ta.TenantId).Should().BeEmpty();
    }

    private sealed class CancelAfterFirstBatch(CancellationTokenSource cts) : IAuditLog
    {
        public int Appends { get; private set; }

        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default)
        {
            if (++Appends == 1)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        }
    }

    [DockerFact]
    public async Task Backfill_resumes_after_an_interruption_without_touching_converted_rows()
    {
        var tenant = TestTenantContext.New();
        var (_, rows) = await SeedAsync(tenant, "C|1", "C|2", "C|3");

        using var cts = new CancellationTokenSource();
        var audit = new CancelAfterFirstBatch(cts);
        var interrupted = async () => await NewBackfill(audit: audit).RunAsync(dryRun: false, batchSize: 1, ct: cts.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();
        audit.Appends.Should().Be(1, "progress is recorded per batch");

        var converted = new List<(Guid Id, string Value)>();
        foreach (var r in rows)
        {
            if (await RawFingerprintAsync(r.Id) is { } v && v.StartsWith("b1:", StringComparison.Ordinal))
            {
                converted.Add((r.Id, v));
            }
        }

        converted.Should().HaveCount(1);

        var resumed = await NewBackfill().RunAsync(dryRun: false, batchSize: 1);
        resumed.Single(r => r.Table == "transactions").Rewritten.Should().Be(2);
        (await RawFingerprintAsync(converted[0].Id)).Should().Be(converted[0].Value);
    }

    [DockerFact]
    public async Task A_unique_collision_is_counted_and_left_clear_instead_of_aborting_the_run()
    {
        var tenant = TestTenantContext.New();
        var (_, rows) = await SeedAsync(tenant, "DUP|X", "OTHER|Y");
        var blindOfX = BlindFingerprint.Of(_rig.Indexer, tenant.TenantId, "DUP|X");
        // A second row already stored under the blind form of the first one's clear text (a duplicate that slipped in during a rollout).
        await ExecAsync("UPDATE transactions SET fingerprint = @f WHERE id = @id", ("f", blindOfX), ("id", rows[1].Id));

        var report = await NewBackfill().RunAsync(dryRun: false);

        report.Single(r => r.Table == "transactions").Collisions.Should().Be(1);
        (await RawFingerprintAsync(rows[0].Id)).Should().Be("DUP|X", "the clear row is left for a human to look at");
        (await RawFingerprintAsync(rows[1].Id)).Should().Be(blindOfX);
    }

    // ── dual lookup ──────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Existing_fingerprint_lookup_matches_a_row_stored_in_either_form_and_tombstones_in_either_form()
    {
        var tenant = TestTenantContext.New();
        var blind = _rig.Protector(BlindFingerprintMode.WriteBlind);
        var (account, rows) = await SeedAsync(tenant, null, null);
        var clearRow = Clear(AccountOf(account), "Clear Coffee");
        var blindRow = blind.Stored(tenant.TenantId, Clear(AccountOf(account), "Blind Coffee"));
        await ExecAsync("UPDATE transactions SET fingerprint = @f WHERE id = @id", ("f", clearRow), ("id", rows[0].Id));
        await ExecAsync("UPDATE transactions SET fingerprint = @f WHERE id = @id", ("f", blindRow), ("id", rows[1].Id));
        var tombstoneClear = Clear(AccountOf(account), "Merged Away");
        await ExecAsync(
            "INSERT INTO merged_transactions (tenant_id, duplicate_id, survivor_id, fingerprint, auto, reason, snapshot) VALUES (@t, @d, @s, @f, false, 'r', '{}')",
            ("t", tenant.TenantId), ("d", Guid.NewGuid()), ("s", rows[0].Id), ("f", tombstoneClear));

        await using var db = _fixture.CreateDbContext(tenant);
        var repo = new TransactionRepository(db);

        // A clear-writing stage (and the blind stage) asks for every form of each fingerprint it is about to insert.
        var asked = new[] { "Clear Coffee", "Blind Coffee", "Merged Away", "Brand New" }
            .Select(d => (Description: d, Forms: blind.Forms(tenant.TenantId, Clear(AccountOf(account), d))))
            .ToList();
        var existing = await repo.GetExistingFingerprintsAsync(asked.SelectMany(a => a.Forms));

        var duplicates = asked.Where(a => a.Forms.Any(existing.Contains)).Select(a => a.Description);
        duplicates.Should().BeEquivalentTo(["Clear Coffee", "Blind Coffee", "Merged Away"], "old and new forms of the same transaction are the same transaction");
    }

    // ── guard ────────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task The_guard_reports_blind_fingerprints_when_no_blind_stage_is_on_and_is_quiet_otherwise()
    {
        var tenant = TestTenantContext.New();
        await SeedAsync(tenant, "CLEAR|ONLY");
        await using var source = NpgsqlDataSource.Create(_fixture.ConnectionString);
        (await FindBlindFindingsAsync(source, BlindFingerprintMode.Off)).Should().BeEmpty("nothing is blind yet");

        await NewBackfill().RunAsync(dryRun: false);

        var off = await FindBlindFindingsAsync(source, BlindFingerprintMode.Off);
        off.Should().ContainSingle(f => f.StartsWith("transactions.fingerprint ", StringComparison.Ordinal))
            .Which.Should().Contain("BlindFingerprintRead");
        (await FindBlindFindingsAsync(source, BlindFingerprintMode.ReadBoth)).Should().BeEmpty();
        (await FindBlindFindingsAsync(source, BlindFingerprintMode.WriteBlind)).Should().BeEmpty();
    }
}
