using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// ADR 0023 P4 rollback against real Postgres: <c>--column-encryption-decrypt-all</c> (round trip, idempotence, resume, dry run, never creates a key,
/// tampered envelopes left alone, one tenant), the write-off mode that lets it converge, and the flag-off ciphertext guard.
/// </summary>
[Collection("Integration")]
public sealed class ColumnEncryptionRollbackTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public ColumnEncryptionRollbackTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private FlowLedgerDbContext Ctx(TestTenantContext? tenant, ColumnEncryptionRig? rig)
    {
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(_fixture.ConnectionString);
        rig?.Apply(builder);
        return new FlowLedgerDbContext(builder.Options, new NoOpDomainEventDispatcher(), (ITenantContext?)tenant ?? UnscopedTenantContext.Instance);
    }

    private static Account NewAccount(TestTenantContext tenant, string name) =>
        Account.Create(TenantId.From(tenant.TenantId), name, AccountType.Checking, new Money(10m, Currency.Usd), TestClock.Provider);

    private async Task<string?> RawAsync(string table, string column, Guid id)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT \"{column}\" FROM \"{table}\" WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private async Task SetRawAsync(string table, string column, Guid id, string value)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"UPDATE \"{table}\" SET \"{column}\" = @v WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("v", value);
        cmd.Parameters.AddWithValue("id", id);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private ColumnEncryptionBackfill NewBackfill(ColumnEncryptionRig rig, IAuditLog? audit = null) =>
        new(NpgsqlDataSource.Create(_fixture.ConnectionString), rig.Cipher, audit, TimeProvider.System);

    /// <summary>Plaintext rows (flag off) for two tenants, then encrypted by the real backfill so the database holds envelopes.</summary>
    private async Task<(TestTenantContext A, TestTenantContext B, List<Account> Accounts, SheetBillRecord Bill)> SeedEncryptedAsync(ColumnEncryptionRig rig)
    {
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var accounts = new List<Account> { NewAccount(ta, "A one"), NewAccount(ta, "A two"), NewAccount(tb, "B one") };
        var bill = new SheetBillRecord { Id = Guid.NewGuid(), TenantId = tb.TenantId, Name = "Bill", Payer = "Dana", MatchText = "DANA CO", CreatedAt = TestClock.Instant };
        await using (var db = Ctx(null, rig: null))
        {
            db.Accounts.AddRange(accounts);
            db.SheetBills.Add(bill);
            await db.SaveChangesAsync();
        }

        await NewBackfill(rig).RunAsync(dryRun: false);
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().StartWith("e1:");
        return (ta, tb, accounts, bill);
    }

    [DockerFact]
    public async Task Decrypt_all_restores_the_original_plaintext_and_the_app_reads_it_with_the_flag_off()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, tb, accounts, bill) = await SeedEncryptedAsync(rig);

        var report = await NewBackfill(rig).DecryptAllAsync(dryRun: false, batchSize: 2);

        var name = report.Single(r => r.Table == "accounts" && r.Column == "name");
        (name.Found, name.Decrypted, name.Failed, name.Remaining).Should().Be((3L, 3L, 0L, 0L));
        report.Sum(r => r.Remaining).Should().Be(0);
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be("A one");
        (await RawAsync("accounts", "name", accounts[2].Id)).Should().Be("B one");
        (await RawAsync("sheet_bills", "payer", bill.Id)).Should().Be("Dana");
        (await RawAsync("sheet_bills", "match_text", bill.Id)).Should().Be("DANA CO");

        // With no interceptor at all (the flag is off) the application reads exactly what it wrote before the backfill.
        await using var asA = Ctx(ta, rig: null);
        (await asA.Accounts.ToListAsync()).Select(a => a.Name).Should().BeEquivalentTo(["A one", "A two"]);
        await using var asB = Ctx(tb, rig: null);
        (await asB.SheetBills.SingleAsync()).Payer.Should().Be("Dana");

        // And the verify pass agrees that nothing is encrypted any more.
        (await NewBackfill(rig).VerifyAsync()).Sum(r => r.Envelopes).Should().Be(0);
    }

    [DockerFact]
    public async Task Decrypt_all_is_idempotent_and_a_rerun_touches_nothing()
    {
        var rig = new ColumnEncryptionRig(true);
        await SeedEncryptedAsync(rig);
        await NewBackfill(rig).DecryptAllAsync(dryRun: false);

        var again = await NewBackfill(rig).DecryptAllAsync(dryRun: false);

        again.Sum(r => r.Found).Should().Be(0);
        again.Sum(r => r.Decrypted).Should().Be(0);
        again.Sum(r => r.Remaining).Should().Be(0);
    }

    [DockerFact]
    public async Task Decrypt_all_dry_run_counts_writes_nothing_and_audits_nothing()
    {
        var rig = new ColumnEncryptionRig(true);
        var (_, _, accounts, _) = await SeedEncryptedAsync(rig);
        var before = (await RawAsync("accounts", "name", accounts[0].Id))!;
        var audit = new CountingAudit();

        var report = await NewBackfill(rig, audit).DecryptAllAsync(dryRun: true);

        report.Single(r => r.Table == "accounts" && r.Column == "name").Found.Should().Be(3);
        report.Sum(r => r.Decrypted).Should().Be(0);
        report.Single(r => r.Table == "accounts" && r.Column == "name").Remaining.Should().Be(3);
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be(before);
        audit.Events.Should().BeEmpty();
    }

    [DockerFact]
    public async Task Decrypt_all_records_one_audit_event_per_batch()
    {
        var rig = new ColumnEncryptionRig(true);
        await SeedEncryptedAsync(rig);
        var audit = new CountingAudit();

        await NewBackfill(rig, audit).DecryptAllAsync(dryRun: false, batchSize: 2);

        audit.Events.Should().OnlyContain(e => e.Action == "column-encryption.decrypt-all");
        audit.Events.Count(e => e.Target!.StartsWith("accounts.name ", StringComparison.Ordinal)).Should().Be(2, "three rows in pages of two");
    }

    [DockerFact]
    public async Task Decrypt_all_never_creates_a_key_and_leaves_an_envelope_it_cannot_open_untouched()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, tb, accounts, _) = await SeedEncryptedAsync(rig);
        var stored = (await RawAsync("accounts", "name", accounts[0].Id))!;

        var keyless = new ColumnEncryptionRig(true); // same database, but a key store that knows nobody
        var report = await NewBackfill(keyless).DecryptAllAsync(dryRun: false);

        keyless.Store.GetKeys(ta.TenantId).Should().BeEmpty();
        keyless.Store.GetKeys(tb.TenantId).Should().BeEmpty("decrypt-all only ever opens envelopes; creating a key would just mint one that cannot open anything");
        report.Sum(r => r.Decrypted).Should().Be(0);
        report.Single(r => r.Table == "accounts" && r.Column == "name").Failed.Should().Be(3);
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be(stored);
    }

    [DockerFact]
    public async Task Decrypt_all_skips_a_tampered_envelope_reports_it_and_still_decrypts_the_rest()
    {
        var rig = new ColumnEncryptionRig(true);
        var (_, _, accounts, _) = await SeedEncryptedAsync(rig);
        var stored = (await RawAsync("accounts", "name", accounts[0].Id))!;
        var tampered = stored[..^2] + (stored[^2] == 'A' ? "B" : "A") + stored[^1];
        await SetRawAsync("accounts", "name", accounts[0].Id, tampered);

        var report = await NewBackfill(rig).DecryptAllAsync(dryRun: false);

        var name = report.Single(r => r.Table == "accounts" && r.Column == "name");
        (name.Decrypted, name.Failed, name.Remaining).Should().Be((2L, 1L, 1L), "the broken row stays encrypted, so the flag must not go off yet");
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be(tampered);
        (await RawAsync("accounts", "name", accounts[1].Id)).Should().Be("A two");
    }

    [DockerFact]
    public async Task Decrypt_all_can_be_limited_to_one_tenant()
    {
        var rig = new ColumnEncryptionRig(true);
        var (_, tb, accounts, _) = await SeedEncryptedAsync(rig);

        var report = await NewBackfill(rig).DecryptAllAsync(dryRun: false, onlyTenant: tb.TenantId);

        (await RawAsync("accounts", "name", accounts[2].Id)).Should().Be("B one");
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().StartWith("e1:");
        report.Single(r => r.Table == "accounts" && r.Column == "name").Remaining.Should().Be(0, "remaining is counted for the tenant that was asked about");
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

    private sealed class CountingAudit : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default)
        {
            Events.Add(auditEvent);
            return Task.CompletedTask;
        }
    }

    [DockerFact]
    public async Task Decrypt_all_resumes_after_an_interruption()
    {
        var rig = new ColumnEncryptionRig(true);
        var (_, _, accounts, _) = await SeedEncryptedAsync(rig);

        using var cts = new CancellationTokenSource();
        var interrupted = async () => await NewBackfill(rig, new CancelAfterFirstBatch(cts)).DecryptAllAsync(dryRun: false, batchSize: 1, ct: cts.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();

        var plainSoFar = 0;
        foreach (var a in accounts)
        {
            if (await RawAsync("accounts", "name", a.Id) is { } v && !v.StartsWith("e1:", StringComparison.Ordinal))
            {
                plainSoFar++;
            }
        }

        plainSoFar.Should().Be(1, "exactly the first batch was committed");

        var resumed = await NewBackfill(rig).DecryptAllAsync(dryRun: false, batchSize: 1);
        resumed.Single(r => r.Table == "accounts" && r.Column == "name").Decrypted.Should().Be(2);
        resumed.Sum(r => r.Remaining).Should().Be(0);
    }

    // ── write-off mode ───────────────────────────────────────────────────────

    [DockerFact]
    public async Task Write_off_mode_still_reads_envelopes_but_stores_new_and_edited_rows_as_plaintext()
    {
        var sealing = new ColumnEncryptionRig(true);
        var (ta, _, accounts, _) = await SeedEncryptedAsync(sealing);
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(_fixture.ConnectionString);
        builder.AddInterceptors(sealing.InterceptorsWith(allowLegacyPlaintext: true, sealWrites: false).All); builder.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));

        var fresh = NewAccount(ta, "Created during rollback");
        await using (var db = new FlowLedgerDbContext(builder.Options, new NoOpDomainEventDispatcher(), ta))
        {
            var existing = await db.Accounts.FirstAsync(a => a.Id == accounts[0].Id);
            existing.Name.Should().Be("A one", "reads still open envelopes");
            db.Accounts.Add(fresh);
            await db.SaveChangesAsync();
        }

        (await RawAsync("accounts", "name", fresh.Id)).Should().Be("Created during rollback", "a new row is plaintext in rollback mode");
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().StartWith("e1:", "an untouched row is still an envelope until decrypt-all rewrites it");

        // decrypt-all converges: nothing seals new ciphertext while it runs.
        var report = await NewBackfill(sealing).DecryptAllAsync(dryRun: false);
        report.Sum(r => r.Remaining).Should().Be(0);
        (await RawAsync("accounts", "name", fresh.Id)).Should().Be("Created during rollback");
    }

    // ── guard ────────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task The_guard_reports_ciphertext_behind_a_flag_that_is_off_and_goes_quiet_after_decrypt_all()
    {
        var rig = new ColumnEncryptionRig(true);
        await SeedEncryptedAsync(rig);
        await using var source = NpgsqlDataSource.Create(_fixture.ConnectionString);

        var off = await ProtectionStateGuard.FindAsync(source, columnEncryptionOn: false, BlindFingerprintMode.WriteBlind, default);
        off.Should().Contain(f => f.StartsWith("accounts.name ", StringComparison.Ordinal))
            .And.Contain(f => f.StartsWith("sheet_bills.payer ", StringComparison.Ordinal));

        var on = await ProtectionStateGuard.FindAsync(source, columnEncryptionOn: true, BlindFingerprintMode.WriteBlind, default);
        on.Should().BeEmpty("with the flag on the ciphertext is expected");

        await NewBackfill(rig).DecryptAllAsync(dryRun: false);
        (await ProtectionStateGuard.FindAsync(source, columnEncryptionOn: false, BlindFingerprintMode.WriteBlind, default)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task Free_text_that_merely_starts_like_an_envelope_is_neither_a_guard_finding_nor_ciphertext_to_decrypt()
    {
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "e1:2:this is just how the owner named it");
        await using (var db = Ctx(null, rig: null))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        await using var source = NpgsqlDataSource.Create(_fixture.ConnectionString);
        (await ProtectionStateGuard.FindAsync(source, columnEncryptionOn: false, BlindFingerprintMode.Off, default)).Should().BeEmpty("a default install with an odd account name must still start");

        var report = await NewBackfill(new ColumnEncryptionRig(true)).DecryptAllAsync(dryRun: false);
        report.Sum(r => r.Found).Should().Be(0);
        report.Sum(r => r.Remaining).Should().Be(0);
        (await RawAsync("accounts", "name", account.Id)).Should().Be("e1:2:this is just how the owner named it");
    }

    [Fact]
    public void Rollback_write_mode_with_strict_reads_is_refused_at_registration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TenantEncryption:Enabled"] = "true",
            ["TenantProtection:ColumnEncryption"] = "true",
            ["TenantProtection:ColumnEncryptionWrite"] = "false",
            ["TenantProtection:ColumnEncryptionAllowLegacyPlaintext"] = "false",
        }).Build();

        var act = () => new ServiceCollection().AddColumnEncryption(config);

        act.Should().Throw<InvalidOperationException>().WithMessage("*rollback mode*ColumnEncryptionAllowLegacyPlaintext=true*");
        // Rollback mode with the default (tolerant) reads is fine.
        config["TenantProtection:ColumnEncryptionAllowLegacyPlaintext"] = "true";
        act.Should().NotThrow();
    }

    private ProtectionStateGuardService Service(string? mode, bool columnEncryption, ProtectionState state)
    {
        var settings = new Dictionary<string, string?> { ["TenantProtection:ColumnEncryption"] = columnEncryption ? "true" : "false" };
        if (mode is not null)
        {
            settings[ProtectionStateGuard.ModeKey] = mode;
        }

        var services = new ServiceCollection().AddSingleton(NpgsqlDataSource.Create(_fixture.ConnectionString)).BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ProtectionStateGuardService(services, config, state, NullLogger<ProtectionStateGuardService>.Instance);
    }

    [DockerFact]
    public async Task The_guard_service_fails_closed_by_default_and_names_the_way_out()
    {
        await SeedEncryptedAsync(new ColumnEncryptionRig(true));
        var state = new ProtectionState();

        var start = async () => await Service(mode: null, columnEncryption: false, state).StartAsync(default);

        (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*refuses to start*decrypt-all*CiphertextGuard=Warn*");
        state.Findings.Should().NotBeEmpty();
    }

    [DockerFact]
    public async Task The_guard_service_in_warn_mode_starts_but_marks_readiness_degraded()
    {
        await SeedEncryptedAsync(new ColumnEncryptionRig(true));
        var state = new ProtectionState();

        await Service("Warn", columnEncryption: false, state).StartAsync(default);

        state.Findings.Should().NotBeEmpty();
        var health = await new ProtectionStateHealthCheck(state).CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        health.Status.Should().Be(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded);
    }

    [DockerFact]
    public async Task The_guard_service_is_silent_when_the_flag_is_on_the_mode_is_off_or_nothing_is_encrypted()
    {
        await SeedEncryptedAsync(new ColumnEncryptionRig(true));

        await Service(mode: null, columnEncryption: true, new ProtectionState()).StartAsync(default);
        await Service("Off", columnEncryption: false, new ProtectionState()).StartAsync(default);

        await _fixture.ResetAsync();
        var state = new ProtectionState();
        await Service(mode: null, columnEncryption: false, state).StartAsync(default);
        state.Findings.Should().BeEmpty("a deployment that never enabled protection is untouched");
    }
}
