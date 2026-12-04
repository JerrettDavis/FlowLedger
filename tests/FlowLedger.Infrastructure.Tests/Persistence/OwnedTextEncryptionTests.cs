using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.SharedKernel.Encryption;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// Issue #310 against real Postgres: the notes of owned rows that have no tenant column (<c>transaction_splits.notes</c>, <c>asset_valuations.note</c>) are
/// stored as envelopes under their owner's tenant, read back as plaintext on every read shape, bound to their row, backfilled, verified and rolled back by the
/// same commands as every other column, and invisible (byte identical to today) while the group is off.
/// </summary>
[Collection("Integration")]
public sealed class OwnedTextEncryptionTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public OwnedTextEncryptionTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private const EncryptedColumnGroups OwnedGroups = EncryptedColumnGroups.Core | EncryptedColumnGroups.OwnedText;

    // One key store per test (xUnit builds one instance per test); the other views share its cipher, so every view of a test's data uses the same keys.
    private readonly ColumnEncryptionRig _rig = new(allowLegacyPlaintext: false, groups: OwnedGroups);

    private ColumnEncryptionRig OwnedRig => _rig;

    private ColumnEncryptionRig LenientRig => _lenient ??= _rig.View(allowLegacyPlaintext: true, OwnedGroups);

    private ColumnEncryptionRig? _lenient;

    private ColumnEncryptionRig CoreOnlyRig => _coreOnly ??= _rig.View(allowLegacyPlaintext: true, EncryptedColumnGroups.Core);

    private ColumnEncryptionRig? _coreOnly;

    private FlowLedgerDbContext Ctx(ITenantContext? tenant, ColumnEncryptionRig? rig, ColumnEncryptionInterceptors? interceptors = null)
    {
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(_fixture.ConnectionString);
        if (interceptors is not null)
        {
            builder.AddInterceptors(interceptors.All);
            builder.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
        }
        else
        {
            rig?.Apply(builder);
        }

        return new FlowLedgerDbContext(builder.Options, new NoOpDomainEventDispatcher(), tenant ?? UnscopedTenantContext.Instance);
    }

    private ColumnEncryptionBackfill NewBackfill(ColumnEncryptionRig rig, EncryptedColumnGroups groups = EncryptedColumnGroups.Core | EncryptedColumnGroups.OwnedText) =>
        new(NpgsqlDataSource.Create(_fixture.ConnectionString), rig.Cipher, null, TimeProvider.System, groups);

    private async Task<List<string?>> RawAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var rows = new List<string?>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        }

        return rows;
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

    private Task<List<string?>> SplitNotesRawAsync(Guid tenant) =>
        RawAsync("SELECT s.notes FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = @t ORDER BY s.notes NULLS FIRST, s.id", ("t", tenant));

    private Task<List<string?>> ValuationNotesRawAsync(Guid tenant) =>
        RawAsync("SELECT v.note FROM asset_valuations v JOIN assets a ON a.id = v.asset_id WHERE a.tenant_id = @t ORDER BY v.note NULLS FIRST", ("t", tenant));

    private static Money Usd(decimal amount) => new(amount, Currency.Usd);

    private sealed record Seed(TestTenantContext Tenant, Guid Account, List<Transaction> Transactions, Asset Asset);

    /// <summary>One account, three transactions (two split, one with a null and a blank-trimmed split note) and an asset with a noted valuation, saved through <paramref name="rig"/>.</summary>
    private async Task<Seed> SeedAsync(ColumnEncryptionRig? rig, TestTenantContext? tenant = null)
    {
        tenant ??= TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        await using var db = Ctx(tenant, rig);
        var account = Account.Create(tenantId, "Checking", AccountType.Checking, Usd(100m), TestClock.Provider);
        db.Accounts.Add(account);
        var transactions = new List<Transaction>();
        for (var i = 0; i < 3; i++)
        {
            var tx = Transaction.RecordActual(tenantId, account.AccountId, Usd(10m + i), TransactionDirection.Debit, $"Coffee {i}", new DateOnly(2026, 11, 1 + i), null, TransactionSource.Manual, TestClock.Provider);
            tx.SetSplits(i == 2
                ? [new TransactionSplit(Usd(4m), null, null), new TransactionSplit(Usd(8m), null, null)]
                : [new TransactionSplit(Usd(4m), null, $"Dana's share {i}"), new TransactionSplit(Usd(6m + i), null, $"mine {i}")]);
            db.Transactions.Add(tx);
            transactions.Add(tx);
        }

        var asset = Asset.Create(tenantId, "House", AssetCategory.RealEstate, Usd(300_000m), new DateOnly(2026, 1, 1), TestClock.Provider);
        asset.RecordValuation(Usd(310_000m), new DateOnly(2026, 6, 1), AssetValuationSources.Manual, TestClock.Provider, "appraisal by Dana");
        db.Assets.Add(asset);
        await db.SaveChangesAsync();
        return new Seed(tenant, account.AccountId.Value, transactions, asset);
    }

    private static readonly string[] SplitNotes = ["Dana's share 0", "Dana's share 1", "mine 0", "mine 1"];

    // ── flag on: round trip ─────────────────────────────────────────────────────

    [DockerFact]
    public async Task Owned_notes_are_stored_as_envelopes_and_every_read_shape_returns_the_plaintext()
    {
        var seed = await SeedAsync(OwnedRig);

        var rawSplits = await SplitNotesRawAsync(seed.Tenant.TenantId);
        rawSplits.Where(n => n is not null && n.StartsWith("e1:", StringComparison.Ordinal)).Should().HaveCount(4, "the four non-empty notes are sealed");
        rawSplits.Count(n => n is null).Should().Be(2, "a note that is null stays null and is never sealed");
        rawSplits.Should().NotContain(n => n != null && n.Contains("Dana", StringComparison.Ordinal));
        (await ValuationNotesRawAsync(seed.Tenant.TenantId)).Should().OnlyContain(n => n != null && n.StartsWith("e1:", StringComparison.Ordinal), "the initial value note and the appraisal note");

        // Tracking load with Include.
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            var loaded = await db.Transactions.Include(t => t.Splits).ToListAsync();
            loaded.SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n is not null).Should().BeEquivalentTo(SplitNotes);
            (await db.Assets.Include(a => a.Valuations).SingleAsync()).Valuations.Select(v => v.Note).Should().BeEquivalentTo(["Initial value", "appraisal by Dana"]);
        }

        // AsNoTracking, and the SelectMany projection the aggregate store uses.
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            var noTracking = await db.Transactions.AsNoTracking().Include(t => t.Splits).ToListAsync();
            noTracking.SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n is not null).Should().BeEquivalentTo(SplitNotes);
            var parts = await db.Transactions.SelectMany(t => t.Splits, (t, s) => new { t, s }).ToListAsync();
            parts.Select(p => p.s.Notes).Where(n => n is not null).Should().BeEquivalentTo(SplitNotes);
            var one = await db.Transactions.AsNoTracking().Include(t => t.Splits).SingleAsync(t => t.Id == seed.Transactions[0].Id);
            one.Splits.Select(s => s.Notes).Should().BeEquivalentTo("Dana's share 0", "mine 0");
        }

        // The flag-off view of the same rows: exactly the stored text (the envelope), so a host with the group off would be a bug on ciphertext (the startup guard catches it).
        await using (var off = Ctx(seed.Tenant, rig: null))
        {
            (await off.Transactions.Include(t => t.Splits).ToListAsync()).SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n is not null).Should().OnlyContain(n => n!.StartsWith("e1:", StringComparison.Ordinal));
        }
    }

    [DockerFact]
    public async Task Edits_replacements_and_additions_stay_sealed_and_an_unedited_load_then_save_changes_nothing()
    {
        var seed = await SeedAsync(OwnedRig);
        var before = await SplitNotesRawAsync(seed.Tenant.TenantId);

        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            await db.Transactions.Include(t => t.Splits).ToListAsync();
            (await db.SaveChangesAsync()).Should().Be(0, "a tracked load with no edit issues no UPDATE");
        }

        (await SplitNotesRawAsync(seed.Tenant.TenantId)).Should().Equal(before);

        // Replacing the splits (what SetSplits does: delete the old rows, insert the new ones) seals the new notes under the same transaction.
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            var tx = await db.Transactions.Include(t => t.Splits).SingleAsync(t => t.Id == seed.Transactions[0].Id);
            tx.SetSplits([new TransactionSplit(Usd(5m), null, "new note A"), new TransactionSplit(Usd(3m), null, "new note B"), new TransactionSplit(Usd(2m), null, "new note C")]);
            await db.SaveChangesAsync();
            tx.Splits.Select(s => s.Notes).Should().BeEquivalentTo("new note A", "new note B", "new note C");
        }

        (await SplitNotesRawAsync(seed.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => n!.StartsWith("e1:", StringComparison.Ordinal));
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            (await db.Transactions.Include(t => t.Splits).SingleAsync(t => t.Id == seed.Transactions[0].Id)).Splits.Select(s => s.Notes).Should().BeEquivalentTo("new note A", "new note B", "new note C");
        }

        // A new valuation on a tracked asset (the owner is already tracked) is sealed too.
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            var asset = await db.Assets.Include(a => a.Valuations).SingleAsync();
            asset.RecordValuation(Usd(320_000m), new DateOnly(2026, 9, 1), AssetValuationSources.Manual, TestClock.Provider, "second appraisal");
            await db.SaveChangesAsync();
        }

        (await ValuationNotesRawAsync(seed.Tenant.TenantId)).Should().HaveCount(3).And.OnlyContain(n => n!.StartsWith("e1:", StringComparison.Ordinal));
        await using (var db = Ctx(seed.Tenant, OwnedRig))
        {
            (await db.Assets.Include(a => a.Valuations).SingleAsync()).Valuations.Select(v => v.Note).Should().Contain("second appraisal");
        }
    }

    // ── binding ─────────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task A_split_note_moved_to_another_transaction_or_tenant_does_not_open()
    {
        var one = await SeedAsync(OwnedRig);
        var two = await SeedAsync(OwnedRig);

        // Copy one transaction's sealed note onto a split of another transaction of the same tenant.
        await ExecAsync(
            "UPDATE transaction_splits SET notes = (SELECT notes FROM transaction_splits WHERE transaction_id = @from LIMIT 1) WHERE transaction_id = @to",
            ("from", one.Transactions[0].Id), ("to", one.Transactions[1].Id));
        await using (var db = Ctx(one.Tenant, OwnedRig))
        {
            var act = async () => await db.Transactions.Include(t => t.Splits).AsNoTracking().ToListAsync();
            await act.Should().ThrowAsync<EnvelopeDecryptionException>("the envelope is bound to the transaction it was written for");
        }

        // Another tenant's note on this tenant's split (the DEK differs), even though the row id matches.
        await ExecAsync(
            "UPDATE transaction_splits SET notes = (SELECT notes FROM transaction_splits WHERE transaction_id = @from LIMIT 1) WHERE transaction_id = @to",
            ("from", two.Transactions[0].Id), ("to", one.Transactions[0].Id));
        await using (var db = Ctx(one.Tenant, OwnedRig))
        {
            var act = async () => await db.Transactions.Include(t => t.Splits).AsNoTracking().SingleAsync(t => t.Id == one.Transactions[0].Id);
            await act.Should().ThrowAsync<EnvelopeDecryptionException>();
        }
    }

    [DockerFact]
    public async Task A_context_without_a_tenant_scope_opens_owned_notes_only_through_the_owner_it_loaded_and_fails_closed_otherwise()
    {
        var seed = await SeedAsync(OwnedRig);

        await using (var admin = Ctx(null, OwnedRig))
        {
            var withOwner = await admin.Transactions.Include(t => t.Splits).AsNoTracking().Where(t => t.Id == seed.Transactions[0].Id).ToListAsync();
            withOwner.Single().Splits.Select(s => s.Notes).Should().BeEquivalentTo("Dana's share 0", "mine 0");
        }

        await using (var admin = Ctx(null, OwnedRig))
        {
            var act = async () => await admin.Transactions.AsNoTracking().SelectMany(t => t.Splits).ToListAsync();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant cannot be determined*");
        }

        // A different tenant's scope cannot reach the rows at all (the owner's tenant filter), so there is nothing to open under the wrong tenant.
        await using (var other = Ctx(TestTenantContext.New(), OwnedRig))
        {
            (await other.Transactions.Include(t => t.Splits).ToListAsync()).Should().BeEmpty();
        }
    }

    // ── flag off: byte identical ────────────────────────────────────────────────

    [DockerFact]
    public async Task With_the_group_off_or_the_flag_off_the_notes_are_stored_exactly_as_before()
    {
        var plain = await SeedAsync(rig: null);
        var core = await SeedAsync(CoreOnlyRig);

        foreach (var seed in new[] { plain, core })
        {
            (await SplitNotesRawAsync(seed.Tenant.TenantId)).Where(n => n != null).Should().BeEquivalentTo(SplitNotes);
            (await ValuationNotesRawAsync(seed.Tenant.TenantId)).Should().BeEquivalentTo(["Initial value", "appraisal by Dana"]);
        }

        // A guard-free query: with the group off a SQL query over the notes is legal and translates.
        await using var db = Ctx(core.Tenant, CoreOnlyRig);
        (await db.Transactions.SelectMany(t => t.Splits).Where(s => s.Notes != null && s.Notes.Contains("Dana")).CountAsync()).Should().Be(2);
        await using var strict = Ctx(core.Tenant, LenientRig);
        var act = () => strict.Transactions.SelectMany(t => t.Splits).Where(s => s.Notes!.Contains("Dana")).ToQueryString();
        act.Should().Throw<InvalidOperationException>().WithMessage("*is encrypted*", "with the group on the query guard refuses SQL over the split notes");
    }

    // ── backfill / verify / decrypt-all ─────────────────────────────────────────

    [DockerFact]
    public async Task Backfill_seals_existing_plaintext_verify_agrees_and_a_rerun_touches_nothing()
    {
        var a = await SeedAsync(rig: null);
        var b = await SeedAsync(rig: null);
        var backfill = NewBackfill(LenientRig);

        var dry = await backfill.RunAsync(dryRun: true, batchSize: 2);
        dry.Single(r => r.Table == "transaction_splits").Found.Should().Be(8);
        dry.Single(r => r.Table == "asset_valuations").Found.Should().Be(4);
        dry.Sum(r => r.Encrypted).Should().Be(0);
        (await SplitNotesRawAsync(a.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => !n!.StartsWith("e1:", StringComparison.Ordinal), "a dry run writes nothing");

        var report = await backfill.RunAsync(dryRun: false, batchSize: 3);
        report.Single(r => r.Table == "transaction_splits").Encrypted.Should().Be(8);
        report.Single(r => r.Table == "asset_valuations").Encrypted.Should().Be(4);
        report.Sum(r => r.Skipped).Should().Be(0);

        (await SplitNotesRawAsync(a.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => n!.StartsWith("e1:", StringComparison.Ordinal));
        var verify = await backfill.VerifyAsync();
        verify.Single(r => r.Table == "transaction_splits").Should().Match<ColumnProgress>(r => r.Found == 0 && r.Envelopes == 8 && r.Sampled == 8 && r.Failed == 0);
        verify.Single(r => r.Table == "asset_valuations").Should().Match<ColumnProgress>(r => r.Found == 0 && r.Envelopes == 4 && r.Failed == 0);

        await using (var db = Ctx(a.Tenant, OwnedRig))
        {
            (await db.Transactions.Include(t => t.Splits).ToListAsync()).SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n != null).Should().BeEquivalentTo(SplitNotes);
        }

        await using (var db = Ctx(b.Tenant, OwnedRig))
        {
            (await db.Assets.Include(x => x.Valuations).SingleAsync()).Valuations.Select(v => v.Note).Should().BeEquivalentTo("Initial value", "appraisal by Dana");
        }

        var again = await backfill.RunAsync(dryRun: false);
        again.Sum(r => r.Found).Should().Be(0, "idempotent: sealed rows are never selected");
    }

    [DockerFact]
    public async Task Backfill_can_be_limited_to_one_tenant_and_leaves_the_other_plaintext()
    {
        var a = await SeedAsync(rig: null);
        var b = await SeedAsync(rig: null);

        var report = await NewBackfill(LenientRig).RunAsync(dryRun: false, batchSize: 2, onlyTenant: a.Tenant.TenantId);

        report.Single(r => r.Table == "transaction_splits").Encrypted.Should().Be(4);
        (await SplitNotesRawAsync(a.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => n!.StartsWith("e1:", StringComparison.Ordinal));
        (await SplitNotesRawAsync(b.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => !n!.StartsWith("e1:", StringComparison.Ordinal));
        var verifyB = await NewBackfill(LenientRig).VerifyAsync(onlyTenant: b.Tenant.TenantId);
        verifyB.Single(r => r.Table == "transaction_splits").Found.Should().Be(4);
    }

    [DockerFact]
    public async Task Decrypt_all_restores_the_plaintext_and_the_app_reads_it_with_the_flag_off()
    {
        var a = await SeedAsync(OwnedRig);
        var b = await SeedAsync(OwnedRig);
        var backfill = NewBackfill(OwnedRig);

        var dry = await backfill.DecryptAllAsync(dryRun: true, batchSize: 3);
        dry.Single(r => r.Table == "transaction_splits").Should().Match<ColumnDecryptProgress>(r => r.Found == 8 && r.Decrypted == 0 && r.Remaining == 8);

        var report = await backfill.DecryptAllAsync(dryRun: false, batchSize: 3);

        report.Sum(r => r.Remaining).Should().Be(0);
        report.Single(r => r.Table == "transaction_splits").Should().Match<ColumnDecryptProgress>(r => r.Found == 8 && r.Decrypted == 8 && r.Failed == 0);
        report.Single(r => r.Table == "asset_valuations").Decrypted.Should().Be(4);
        foreach (var seed in new[] { a, b })
        {
            (await SplitNotesRawAsync(seed.Tenant.TenantId)).Where(n => n != null).Should().BeEquivalentTo(SplitNotes);
            (await ValuationNotesRawAsync(seed.Tenant.TenantId)).Should().BeEquivalentTo(["Initial value", "appraisal by Dana"]);
        }

        // The rollback ends with the flag off and no interceptor: the app reads plaintext, and the startup guard (--require-decrypted) is clean.
        await using (var off = Ctx(a.Tenant, rig: null))
        {
            (await off.Transactions.Include(t => t.Splits).ToListAsync()).SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n != null).Should().BeEquivalentTo(SplitNotes);
        }

        (await backfill.VerifyAsync(groups: EncryptedColumnGroups.OwnedText)).Sum(r => r.Envelopes).Should().Be(0);
        (await backfill.DecryptAllAsync(dryRun: false)).Sum(r => r.Found).Should().Be(0, "idempotent");
        (await ProtectionStateGuardFindAsync(EncryptedColumnGroups.Core)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task The_startup_guard_names_the_owned_flag_when_owned_ciphertext_exists_behind_it()
    {
        await SeedAsync(OwnedRig);

        var findings = await ProtectionStateGuardFindAsync(EncryptedColumnGroups.Core);

        findings.Should().Contain(f => f.Contains("transaction_splits.notes", StringComparison.Ordinal) && f.Contains(ColumnEncryptionSettings.OwnedTextKey, StringComparison.Ordinal));
        findings.Should().Contain(f => f.Contains("asset_valuations.note", StringComparison.Ordinal) && f.Contains(ColumnEncryptionSettings.OwnedTextKey, StringComparison.Ordinal));
        (await ProtectionStateGuardFindAsync(EncryptedColumnGroups.Core | EncryptedColumnGroups.OwnedText)).Should().BeEmpty();
    }

    private async Task<IReadOnlyList<string>> ProtectionStateGuardFindAsync(EncryptedColumnGroups active) =>
        await FlowLedger.Infrastructure.Encryption.ProtectionStateGuard.FindAsync(NpgsqlDataSource.Create(_fixture.ConnectionString), active, BlindFingerprintMode.Off, CancellationToken.None);

    [DockerFact]
    public async Task Write_off_mode_reads_owned_envelopes_but_stores_new_and_edited_notes_as_plaintext_so_decrypt_all_converges()
    {
        var seed = await SeedAsync(OwnedRig);
        var rollback = new ColumnEncryptionInterceptors(OwnedRig.Cipher, allowLegacyPlaintext: true, sealWrites: true, groups: EncryptedColumnGroups.Core | EncryptedColumnGroups.OwnedText, sealGroups: EncryptedColumnGroups.Core);

        await using (var db = Ctx(seed.Tenant, null, rollback))
        {
            var tx = await db.Transactions.Include(t => t.Splits).SingleAsync(t => t.Id == seed.Transactions[0].Id);
            tx.Splits.Select(s => s.Notes).Should().BeEquivalentTo("Dana's share 0", "mine 0");
            tx.SetSplits([new TransactionSplit(Usd(10m), null, "written during rollback")]);
            await db.SaveChangesAsync();
        }

        (await SplitNotesRawAsync(seed.Tenant.TenantId)).Should().Contain("written during rollback");

        var report = await NewBackfill(LenientRig).DecryptAllAsync(dryRun: false);
        report.Sum(r => r.Remaining).Should().Be(0);
        (await SplitNotesRawAsync(seed.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => !n!.StartsWith("e1:", StringComparison.Ordinal));
    }

    [DockerFact]
    public async Task Decrypt_all_leaves_a_tampered_owned_envelope_in_place_and_reports_it()
    {
        var seed = await SeedAsync(OwnedRig);
        await ExecAsync("UPDATE transaction_splits SET notes = (SELECT notes FROM transaction_splits WHERE transaction_id = @from LIMIT 1) WHERE transaction_id = @to", ("from", seed.Transactions[0].Id), ("to", seed.Transactions[1].Id));

        var report = await NewBackfill(OwnedRig).DecryptAllAsync(dryRun: false);

        var splits = report.Single(r => r.Table == "transaction_splits");
        splits.Failed.Should().Be(2, "both splits of the transaction hold an envelope sealed for another transaction");
        splits.Remaining.Should().Be(2);
        splits.Decrypted.Should().Be(2);
    }

    [DockerFact]
    public async Task Reencrypt_rewrites_owned_envelopes_under_the_new_key_version_and_they_still_open()
    {
        var seed = await SeedAsync(OwnedRig);
        OwnedRig.Keys.RotateDek(seed.Tenant.TenantId).Should().Be(2);

        var report = await NewBackfill(OwnedRig).ReencryptAsync(seed.Tenant.TenantId, targetVersion: 2, dryRun: false, batchSize: 2);

        report.Single(r => r.Table == "transaction_splits").Should().Match<ColumnReencryptProgress>(r => r.Rewritten == 4 && r.Remaining == 0 && r.Failed == 0);
        report.Single(r => r.Table == "asset_valuations").Should().Match<ColumnReencryptProgress>(r => r.Rewritten == 2 && r.Remaining == 0);
        (await SplitNotesRawAsync(seed.Tenant.TenantId)).Where(n => n != null).Should().OnlyContain(n => n!.StartsWith("e1:2:", StringComparison.Ordinal));
        await using var db = Ctx(seed.Tenant, OwnedRig);
        (await db.Transactions.Include(t => t.Splits).ToListAsync()).SelectMany(t => t.Splits).Select(s => s.Notes).Where(n => n != null).Should().BeEquivalentTo(SplitNotes);
    }

    // ── tenant export ───────────────────────────────────────────────────────────

    [DockerFact]
    public async Task A_tenant_export_carries_the_owned_notes_as_plaintext_and_a_whole_database_snapshot_keeps_them_sealed()
    {
        var seed = await SeedAsync(OwnedRig);
        var other = await SeedAsync(OwnedRig);
        var dir = Path.Combine(Path.GetTempPath(), "flowledger-owned-" + Guid.NewGuid().ToString("N"));
        try
        {
            var decryptor = new ColumnExportDecryptor(OwnedRig.Cipher);
            var (snapshotDir, _) = await new FlowLedger.Infrastructure.DataSafety.DatabaseSnapshotService(_fixture.ConnectionString)
                .CreateAsync(dir, "export", "export-tenant", CancellationToken.None, seed.Tenant.TenantId, decryptor);
            var splits = await File.ReadAllTextAsync(Path.Combine(snapshotDir, "transaction_splits.csv"));
            splits.Should().Contain("Dana's share 0").And.Contain("mine 1").And.NotContain("e1:1:");
            System.Text.RegularExpressions.Regex.Matches(splits, "Dana's share 0").Should().HaveCount(1, "the other tenant holds the same text but is not exported");
            var valuations = await File.ReadAllTextAsync(Path.Combine(snapshotDir, "asset_valuations.csv"));
            valuations.Should().Contain("appraisal by Dana").And.NotContain("e1:1:");

            var (wholeDir, _) = await new FlowLedger.Infrastructure.DataSafety.DatabaseSnapshotService(_fixture.ConnectionString)
                .CreateAsync(dir, "backup", "backup", CancellationToken.None, null, decryptor);
            (await File.ReadAllTextAsync(Path.Combine(wholeDir, "transaction_splits.csv"))).Should().Contain("e1:1:").And.NotContain("Dana's share");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        other.Tenant.TenantId.Should().NotBe(seed.Tenant.TenantId);
    }
}
