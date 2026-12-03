using System.Security.Cryptography;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.SharedKernel.Encryption;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// ADR 0023 P4 against real Postgres: EF round trip with column encryption on, cross-tenant and cross-row transplants, tamper, legacy
/// plaintext tolerance, no-op saves, failed saves, concurrency reconciliation, and the backfill / verify commands.
/// </summary>
[Collection("Integration")]
public sealed class ColumnEncryptionIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public ColumnEncryptionIntegrationTests(IntegrationTestFixture fixture) => _fixture = fixture;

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

    private async Task SetRawAsync(string table, string column, Guid id, string? value)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"UPDATE \"{table}\" SET \"{column}\" = @v WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("v", (object?)value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id", id);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task<string> XminAsync(string table, Guid id)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT xmin::text FROM \"{table}\" WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    // ── round trip ────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Round_trip_stores_envelopes_and_reads_plaintext_for_every_entity_kind()
    {
        var rig = new ColumnEncryptionRig(allowLegacyPlaintext: false);
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Chase Sapphire 4821");
        var asset = Asset.Create(TenantId.From(tenant.TenantId), "Laptop", AssetCategory.Other, new Money(900m, Currency.Usd), new DateOnly(2026, 1, 1), TestClock.Provider);
        asset.UpdateDetails("Laptop", AssetCategory.Other, "Acme", "X1", "SN-12345-SECRET", "bought from Bob, receipt in the safe", null, null, null);
        var bill = new SheetBillRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.TenantId,
            Name = "Power",
            Payer = "Alice Example",
            Service = "City Power",
            AccountRef = "0042-7781",
            MatchText = "CITY POWER",
            CreatedAt = TestClock.Instant,
        };

        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            db.Assets.Add(asset);
            db.SheetBills.Add(bill);
            await db.SaveChangesAsync();

            // The entity still holds plaintext after the save (the swap is undone).
            account.Name.Should().Be("Chase Sapphire 4821");
            bill.Payer.Should().Be("Alice Example");
        }

        foreach (var (table, column, id) in new[]
        {
            ("accounts", "name", account.Id), ("assets", "serial_number", asset.Id), ("assets", "notes", asset.Id),
            ("sheet_bills", "payer", bill.Id), ("sheet_bills", "service", bill.Id), ("sheet_bills", "account_ref", bill.Id), ("sheet_bills", "match_text", bill.Id),
        })
        {
            (await RawAsync(table, column, id)).Should().StartWith("e1:1:", $"{table}.{column} is stored as an envelope");
        }

        (await RawAsync("sheet_bills", "name", bill.Id)).Should().Be("Power", "a column outside the catalog stays plaintext");
        (await RawAsync("accounts", "name", account.Id)).Should().NotContain("Chase");

        await using (var db = Ctx(tenant, rig))
        {
            (await db.Accounts.SingleAsync()).Name.Should().Be("Chase Sapphire 4821");
            var a = await db.Assets.SingleAsync();
            (a.SerialNumber, a.Notes).Should().Be(("SN-12345-SECRET", "bought from Bob, receipt in the safe"));
            var b = await db.SheetBills.SingleAsync();
            (b.Payer, b.Service, b.AccountRef, b.MatchText).Should().Be(("Alice Example", "City Power", "0042-7781", "CITY POWER"));
        }
    }

    [DockerFact]
    public async Task Flag_off_writes_and_reads_plaintext_exactly_as_before()
    {
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Plain Name");
        await using (var db = Ctx(tenant, rig: null))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        (await RawAsync("accounts", "name", account.Id)).Should().Be("Plain Name");
        await using var read = Ctx(tenant, rig: null);
        (await read.Accounts.Where(a => a.Name == "Plain Name").CountAsync()).Should().Be(1, "the guard and interceptors are absent with the flag off");
    }

    [DockerFact]
    public async Task Same_text_in_two_rows_gets_different_ciphertext()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var (a, b) = (NewAccount(tenant, "Same"), NewAccount(tenant, "Same"));
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.AddRange(a, b);
            await db.SaveChangesAsync();
        }

        (await RawAsync("accounts", "name", a.Id)).Should().NotBe(await RawAsync("accounts", "name", b.Id));
    }

    // ── transplant / tamper / legacy ─────────────────────────────────────────

    [DockerFact]
    public async Task Ciphertext_moved_to_another_tenant_fails_to_decrypt()
    {
        var rig = new ColumnEncryptionRig(false);
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var (a, b) = (NewAccount(ta, "Tenant A secret"), NewAccount(tb, "Tenant B secret"));
        await using (var db = Ctx(null, rig))
        {
            db.Accounts.AddRange(a, b);
            await db.SaveChangesAsync();
        }

        // A bad migration or SQL injection copies tenant A's ciphertext onto tenant B's row.
        await SetRawAsync("accounts", "name", b.Id, await RawAsync("accounts", "name", a.Id));

        await using var asB = Ctx(tb, rig);
        var act = async () => await asB.Accounts.ToListAsync();
        await act.Should().ThrowAsync<EnvelopeDecryptionException>();

        await using var asA = Ctx(ta, rig);
        (await asA.Accounts.SingleAsync()).Name.Should().Be("Tenant A secret", "the source row is untouched");
    }

    [DockerFact]
    public async Task Ciphertext_moved_to_another_row_of_the_same_tenant_fails_to_decrypt()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var (a, b) = (NewAccount(tenant, "First"), NewAccount(tenant, "Second"));
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.AddRange(a, b);
            await db.SaveChangesAsync();
        }

        await SetRawAsync("accounts", "name", b.Id, await RawAsync("accounts", "name", a.Id));

        await using var read = Ctx(tenant, rig);
        var act = async () => await read.Accounts.ToListAsync();
        await act.Should().ThrowAsync<EnvelopeDecryptionException>("the row id is part of the AAD");
    }

    [DockerFact]
    public async Task Tampered_ciphertext_fails_to_decrypt()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Original");
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        var stored = (await RawAsync("accounts", "name", account.Id))!;
        var raw = Convert.FromBase64String(stored[(stored.LastIndexOf(':') + 1)..]);
        raw[^1] ^= 0x01;
        await SetRawAsync("accounts", "name", account.Id, stored[..(stored.LastIndexOf(':') + 1)] + Convert.ToBase64String(raw));

        await using var read = Ctx(tenant, rig);
        var act = async () => await read.Accounts.ToListAsync();
        await act.Should().ThrowAsync<EnvelopeDecryptionException>();
    }

    [DockerFact]
    public async Task Legacy_plaintext_is_tolerated_while_allowed_then_rejected_when_strict_and_rewritten_on_edit()
    {
        var tolerant = new ColumnEncryptionRig(allowLegacyPlaintext: true);
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Legacy name");
        await using (var db = Ctx(tenant, rig: null))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        await using (var db = Ctx(tenant, tolerant))
        {
            var loaded = await db.Accounts.SingleAsync();
            loaded.Name.Should().Be("Legacy name");

            loaded.Rename("Renamed after backfill window opened");
            await db.SaveChangesAsync();
        }

        (await RawAsync("accounts", "name", account.Id)).Should().StartWith("e1:", "an edit rewrites the column as an envelope");

        // Strict mode: plaintext that appears after the backfill is a hard failure, not silently accepted.
        await SetRawAsync("accounts", "name", account.Id, "plaintext sneaked back in");
        await using var strict = Ctx(tenant, new ColumnEncryptionRig(allowLegacyPlaintext: false, kek: RandomNumberGenerator.GetBytes(32)));
        var act = async () => await strict.Accounts.ToListAsync();
        await act.Should().ThrowAsync<EnvelopeDecryptionException>();
    }

    // ── change tracking ───────────────────────────────────────────────────────

    [DockerFact]
    public async Task Load_then_save_with_no_edit_issues_no_update()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Untouched");
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        var (xminBefore, stored) = (await XminAsync("accounts", account.Id), await RawAsync("accounts", "name", account.Id));
        await using (var db = Ctx(tenant, rig))
        {
            var loaded = await db.Accounts.SingleAsync();
            (await db.SaveChangesAsync()).Should().Be(0, "the snapshot holds plaintext, so nothing is modified");
            loaded.Name.Should().Be("Untouched");
        }

        (await XminAsync("accounts", account.Id)).Should().Be(xminBefore);
        (await RawAsync("accounts", "name", account.Id)).Should().Be(stored);
    }

    [DockerFact]
    public async Task Editing_an_unrelated_column_does_not_rewrite_the_encrypted_one()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var bill = new SheetBillRecord { Id = Guid.NewGuid(), TenantId = tenant.TenantId, Name = "Rent", Payer = "Carol", CreatedAt = TestClock.Instant };
        await using (var db = Ctx(tenant, rig))
        {
            db.SheetBills.Add(bill);
            await db.SaveChangesAsync();
        }

        var before = await RawAsync("sheet_bills", "payer", bill.Id);
        await using (var db = Ctx(tenant, rig))
        {
            var loaded = await db.SheetBills.SingleAsync();
            loaded.Section = "Detected";
            await db.SaveChangesAsync();
            loaded.Payer.Should().Be("Carol");
        }

        (await RawAsync("sheet_bills", "payer", bill.Id)).Should().Be(before, "the same envelope: the column was not part of the UPDATE");
        await using var read = Ctx(tenant, rig);
        (await read.SheetBills.SingleAsync()).Payer.Should().Be("Carol");
    }

    [DockerFact]
    public async Task A_failed_save_leaves_plaintext_on_the_entity()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var id = Guid.NewGuid();
        await using (var db = Ctx(tenant, rig))
        {
            db.SheetBills.Add(new SheetBillRecord { Id = id, TenantId = tenant.TenantId, Name = "A", Payer = "First", CreatedAt = TestClock.Instant });
            await db.SaveChangesAsync();
        }

        await using var again = Ctx(tenant, rig);
        var duplicate = new SheetBillRecord { Id = id, TenantId = tenant.TenantId, Name = "B", Payer = "Second", CreatedAt = TestClock.Instant };
        again.SheetBills.Add(duplicate);
        var act = async () => await again.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();

        duplicate.Payer.Should().Be("Second", "the swap is undone when the save fails");
        again.Entry(duplicate).Property(nameof(SheetBillRecord.Payer)).CurrentValue.Should().Be("Second");
        (await RawAsync("sheet_bills", "payer", id)).Should().StartWith("e1:", "the original row is intact");
    }

    [DockerFact]
    public async Task Concurrency_reconciliation_does_not_corrupt_an_encrypted_account_name()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var account = NewAccount(tenant, "Before");
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        await using var sync = Ctx(tenant, rig);
        var stale = await sync.Accounts.SingleAsync();

        await using (var user = Ctx(tenant, rig))
        {
            (await user.Accounts.SingleAsync()).Rename("User rename");
            await user.SaveChangesAsync();
        }

        stale.Rename("Sync rename");
        using var installed = new SyncConflictResolver(sync, NullLogger.Instance).Install();
        await sync.SaveChangesAsync(); // conflicts on xmin, the resolver adopts the new token and retries

        stale.Name.Should().Be("Sync rename");
        await using var read = Ctx(tenant, rig);
        (await read.Accounts.SingleAsync()).Name.Should().Be("Sync rename");
        (await RawAsync("accounts", "name", account.Id)).Should().StartWith("e1:");
    }

    [DockerFact]
    public async Task Guard_rejects_a_filter_on_an_encrypted_column_against_the_real_provider()
    {
        var tenant = TestTenantContext.New();
        await using var db = Ctx(tenant, new ColumnEncryptionRig(false));
        var act = async () => await db.Accounts.Where(a => a.Name == "x").ToListAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is encrypted*");
        (await db.Accounts.Where(a => a.Institution == "x").ToListAsync()).Should().BeEmpty();
    }

    // ── export ────────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Tenant_export_opens_encrypted_columns_but_a_full_snapshot_stays_ciphertext()
    {
        var rig = new ColumnEncryptionRig(false);
        var tenant = TestTenantContext.New();
        var other = TestTenantContext.New();
        const string Tricky = "Savings, \"main\"\nline two";
        await using (var db = Ctx(null, rig))
        {
            db.Accounts.AddRange(NewAccount(tenant, Tricky), NewAccount(other, "Someone else"));
            db.SheetBills.Add(new SheetBillRecord { Id = Guid.NewGuid(), TenantId = tenant.TenantId, Name = "Bill", Payer = null, Service = "", CreatedAt = TestClock.Instant });
            await db.SaveChangesAsync();
        }

        var work = Path.Combine(Path.GetTempPath(), "fl-colenc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var decryptor = new ColumnExportDecryptor(rig.Cipher);
            var scoped = await FlowLedger.Infrastructure.DataSafety.SnapshotImport.ExportScopedZipAsync(_fixture.ConnectionString, Path.Combine(work, "a"), tenant.TenantId, decryptor);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(scoped))
            {
                var accounts = new StreamReader(zip.GetEntry("accounts.csv")!.Open()).ReadToEnd();
                accounts.Should().Contain("\"Savings, \"\"main\"\"\nline two\"").And.NotContain("e1:").And.NotContain("Someone else");
                var bills = new StreamReader(zip.GetEntry("sheet_bills.csv")!.Open()).ReadToEnd();
                bills.Should().Contain("Bill").And.NotContain("e1:");
            }

            var withoutDecryptor = await FlowLedger.Infrastructure.DataSafety.SnapshotImport.ExportScopedZipAsync(_fixture.ConnectionString, Path.Combine(work, "b"), tenant.TenantId, null);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(withoutDecryptor))
            {
                new StreamReader(zip.GetEntry("accounts.csv")!.Open()).ReadToEnd().Should().Contain("e1:1:").And.NotContain("Savings");
            }

            var full = await FlowLedger.Infrastructure.DataSafety.SnapshotImport.ExportScopedZipAsync(_fixture.ConnectionString, Path.Combine(work, "c"), null, decryptor);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(full))
            {
                new StreamReader(zip.GetEntry("accounts.csv")!.Open()).ReadToEnd().Should().Contain("e1:1:", "a whole-database snapshot is never decrypted").And.NotContain("Someone else");
            }
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    // ── backfill / verify ────────────────────────────────────────────────────

    private ColumnEncryptionBackfill NewBackfill(ColumnEncryptionRig rig, IAuditLog? audit = null) =>
        new(NpgsqlDataSource.Create(_fixture.ConnectionString), rig.Cipher, audit, TimeProvider.System);

    private async Task<(TestTenantContext A, TestTenantContext B, List<Account> Accounts, SheetBillRecord Bill)> SeedLegacyAsync()
    {
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var accounts = new List<Account> { NewAccount(ta, "A one"), NewAccount(ta, "A two"), NewAccount(tb, "B one") };
        var bill = new SheetBillRecord { Id = Guid.NewGuid(), TenantId = tb.TenantId, Name = "Bill", Payer = "Dana", MatchText = "DANA CO", CreatedAt = TestClock.Instant };
        await using var db = Ctx(null, rig: null); // flag off: plaintext
        db.Accounts.AddRange(accounts);
        db.SheetBills.Add(bill);
        await db.SaveChangesAsync();
        return (ta, tb, accounts, bill);
    }

    [DockerFact]
    public async Task Backfill_dry_run_counts_writes_nothing_and_creates_no_key()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, tb, accounts, bill) = await SeedLegacyAsync();

        var report = await NewBackfill(rig).RunAsync(dryRun: true);

        report.Single(r => r.Table == "accounts" && r.Column == "name").Found.Should().Be(3);
        report.Single(r => r.Table == "sheet_bills" && r.Column == "payer").Found.Should().Be(1);
        report.Sum(r => r.Encrypted).Should().Be(0);
        rig.Store.GetKeys(ta.TenantId).Should().BeEmpty();
        rig.Store.GetKeys(tb.TenantId).Should().BeEmpty("a dry run never calls Encrypt, which is what creates a tenant's first DEK");
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be("A one");
        (await RawAsync("sheet_bills", "payer", bill.Id)).Should().Be("Dana");
    }

    [DockerFact]
    public async Task Backfill_encrypts_under_each_tenants_key_is_idempotent_and_leaves_the_app_reading_plaintext()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, tb, accounts, bill) = await SeedLegacyAsync();

        var first = await NewBackfill(rig).RunAsync(dryRun: false, batchSize: 2);
        first.Single(r => r.Table == "accounts" && r.Column == "name").Encrypted.Should().Be(3);
        first.Sum(r => r.Skipped).Should().Be(0);
        rig.Store.GetKeys(ta.TenantId).Should().HaveCount(1);
        rig.Store.GetKeys(tb.TenantId).Should().HaveCount(1);

        foreach (var a in accounts)
        {
            (await RawAsync("accounts", "name", a.Id)).Should().StartWith("e1:");
        }

        var stored = await RawAsync("sheet_bills", "payer", bill.Id);
        stored.Should().StartWith("e1:");

        var second = await NewBackfill(rig).RunAsync(dryRun: false);
        second.Sum(r => r.Found).Should().Be(0, "nothing is plaintext any more");
        (await RawAsync("sheet_bills", "payer", bill.Id)).Should().Be(stored, "a re-run never re-encrypts");

        await using var asB = Ctx(tb, rig);
        (await asB.Accounts.SingleAsync()).Name.Should().Be("B one");
        (await asB.SheetBills.SingleAsync()).Payer.Should().Be("Dana");
        await using var asA = Ctx(ta, rig);
        (await asA.Accounts.ToListAsync()).Select(a => a.Name).Should().BeEquivalentTo(["A one", "A two"]);
    }

    private sealed class CancelAfterFirstBatch(CancellationTokenSource cts) : IAuditLog
    {
        public int Appends { get; private set; }

        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default)
        {
            Appends++;
            if (Appends == 1)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        }
    }

    [DockerFact]
    public async Task Backfill_resumes_after_an_interruption_without_double_encrypting()
    {
        var rig = new ColumnEncryptionRig(true);
        var (_, _, accounts, _) = await SeedLegacyAsync();

        using var cts = new CancellationTokenSource();
        var audit = new CancelAfterFirstBatch(cts);
        var interrupted = async () => await NewBackfill(rig, audit).RunAsync(dryRun: false, batchSize: 1, ct: cts.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();
        audit.Appends.Should().Be(1, "progress is recorded per batch");

        var encryptedSoFar = new Dictionary<Guid, string>();
        foreach (var a in accounts)
        {
            if (await RawAsync("accounts", "name", a.Id) is { } v && v.StartsWith("e1:", StringComparison.Ordinal))
            {
                encryptedSoFar[a.Id] = v;
            }
        }

        encryptedSoFar.Should().HaveCount(1, "exactly the first batch was committed");

        var resumed = await NewBackfill(rig).RunAsync(dryRun: false, batchSize: 1);
        resumed.Single(r => r.Table == "accounts" && r.Column == "name").Encrypted.Should().Be(2);

        var (doneId, doneValue) = encryptedSoFar.Single();
        (await RawAsync("accounts", "name", doneId)).Should().Be(doneValue, "the already encrypted row is left untouched");
    }

    [DockerFact]
    public async Task Backfill_can_be_limited_to_one_tenant()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, tb, accounts, _) = await SeedLegacyAsync();

        await NewBackfill(rig).RunAsync(dryRun: false, onlyTenant: tb.TenantId);

        rig.Store.GetKeys(ta.TenantId).Should().BeEmpty();
        (await RawAsync("accounts", "name", accounts[0].Id)).Should().Be("A one");
        (await RawAsync("accounts", "name", accounts[2].Id)).Should().StartWith("e1:");
    }

    [DockerFact]
    public async Task Verify_counts_plaintext_decrypts_a_sample_flags_tampering_and_creates_no_key()
    {
        var rig = new ColumnEncryptionRig(true);
        var (ta, _, accounts, _) = await SeedLegacyAsync();

        var fresh = new ColumnEncryptionRig(true);
        var before = await NewBackfill(fresh).VerifyAsync();
        before.Single(r => r.Table == "accounts" && r.Column == "name").Found.Should().Be(3);
        before.Sum(r => r.Envelopes).Should().Be(0);
        fresh.Store.GetKeys(ta.TenantId).Should().BeEmpty("verify never encrypts");

        await NewBackfill(rig).RunAsync(dryRun: false);
        var clean = await NewBackfill(rig).VerifyAsync();
        var name = clean.Single(r => r.Table == "accounts" && r.Column == "name");
        (name.Found, name.Envelopes, name.Sampled, name.Failed).Should().Be((0L, 3L, 3L, 0L));

        var stored = (await RawAsync("accounts", "name", accounts[0].Id))!;
        await SetRawAsync("accounts", "name", accounts[0].Id, stored[..^2] + (stored[^2] == 'A' ? "B" : "A") + stored[^1]);
        var tampered = await NewBackfill(rig).VerifyAsync();
        tampered.Single(r => r.Table == "accounts" && r.Column == "name").Failed.Should().Be(1);
    }
}
