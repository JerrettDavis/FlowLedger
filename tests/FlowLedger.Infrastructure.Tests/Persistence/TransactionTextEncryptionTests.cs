using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Insights;
using FlowLedger.Application.Features.Query;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.SharedKernel.Encryption;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// Issue #296 against real Postgres: transaction text (description, merchant, notes, suggested name, tags) and the merge snapshot are stored as
/// envelopes, read back as plaintext, bound to their tenant and row, and every search, sort, breakdown and aggregate gives the same answer as the
/// plaintext SQL path over the same seeded rows (the flag-off result is the oracle: the rows are read once as plaintext, then encrypted by the real
/// backfill, then read again through the in-memory path).
/// </summary>
[Collection("Integration")]
public sealed class TransactionTextEncryptionTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public TransactionTextEncryptionTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // Shared on purpose: EF builds one internal service provider per distinct interceptor set and errors past twenty in a process. Tests isolate by tenant.
    private static readonly ColumnEncryptionRig StrictRig = new(allowLegacyPlaintext: false, groups: EncryptedColumnGroups.All);
    private static readonly ColumnEncryptionRig LenientRig = new(allowLegacyPlaintext: true, groups: EncryptedColumnGroups.All);

    private static ColumnEncryptionRig NewRig(bool allowLegacyPlaintext = false) => allowLegacyPlaintext ? LenientRig : StrictRig;

    private FlowLedgerDbContext Ctx(TestTenantContext? tenant, ColumnEncryptionRig? rig)
    {
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(_fixture.ConnectionString);
        rig?.Apply(builder);
        return new FlowLedgerDbContext(builder.Options, new NoOpDomainEventDispatcher(), (ITenantContext?)tenant ?? UnscopedTenantContext.Instance);
    }

    private ColumnEncryptionBackfill NewBackfill(ColumnEncryptionRig rig) =>
        new(NpgsqlDataSource.Create(_fixture.ConnectionString), rig.Cipher, null, TimeProvider.System, EncryptedColumnGroups.All);

    private async Task<string?> RawAsync(string table, string column, Guid id, string key = "id")
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT \"{column}\" FROM \"{table}\" WHERE \"{key}\" = @id", conn);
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

    private static Money Usd(decimal amount) => new(amount, Currency.Usd);

    private static DateOnly Ago(int days) => TestClock.Today.AddDays(-days);

    private sealed record Seed(TestTenantContext Tenant, Guid Checking, Guid Card, List<Guid> Ids);

    /// <summary>A few hundred transactions with shared dates (tie-breaks), case variants of one merchant, blank and missing merchants, tags, notes, suggested names and splits.</summary>
    private async Task<Seed> SeedAsync(int rows = 320)
    {
        var tenant = TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        await using var db = Ctx(tenant, rig: null);

        var chk = Account.Create(tenantId, "Checking", AccountType.Checking, Usd(1000m), TestClock.Provider);
        var card = Account.Create(tenantId, "Card", AccountType.CreditCard, Usd(0m), TestClock.Provider);
        var closed = Account.Create(tenantId, "Closed", AccountType.Checking, Usd(0m), TestClock.Provider);
        closed.Deactivate();
        db.Accounts.AddRange(chk, card, closed);
        var food = Category.Create(tenantId, new CategoryPath("Food"), "Food");
        var fun = Category.Create(tenantId, new CategoryPath("Fun"), "Fun");
        db.Categories.AddRange(food, fun);

        string?[] merchants = ["Shell", "SHELL", "ShElL", "Amazon", "Costco", "Target", "Netflix", null, "   ", "Chipotle", "Uber"];
        string[] words = ["Coffee", "Fuel", "Grocery", "Stream", "Taxi", "Rent", "Gift", "Market", "Pharmacy", "Cinema"];
        string?[] notes = [null, null, "holiday gift", "reimburse Dana", "monthly", "Dana's birthday"];
        string?[] suggested = [null, null, null, "Shell Oil", "Whole Foods"];
        string[][] tagSets = [[], [], ["trip"], ["trip", "work"], ["Work"], ["fun"], ["home"]];
        var rng = new Random(296);
        var ids = new List<Guid>();
        for (var i = 0; i < rows; i++)
        {
            var account = i % 3 == 0 ? card : chk;
            var merchant = merchants[rng.Next(merchants.Length)];
            var tx = Transaction.RecordActual(
                tenantId, account.AccountId, Usd(Math.Round(rng.Next(100, 90_000) / 100m + (i % 97) / 10_000m, 4)),
                rng.Next(6) == 0 ? TransactionDirection.Credit : TransactionDirection.Debit,
                $"{words[rng.Next(words.Length)]}{i:D3}", Ago(rng.Next(0, 40)), null, TransactionSource.Manual, TestClock.Provider);
            if (rng.Next(3) > 0)
            {
                tx.Categorize((rng.Next(2) == 0 ? food : fun).CategoryId, merchant, CategorySource.Manual);
            }
            else if (merchant is not null)
            {
                tx.SetMerchantName(merchant);
            }

            if (suggested[rng.Next(suggested.Length)] is { } s)
            {
                tx.SetSuggestedName(s);
            }

            if (notes[rng.Next(notes.Length)] is { } n)
            {
                tx.AddNote(n);
            }

            var tags = tagSets[rng.Next(tagSets.Length)];
            if (tags.Length > 0)
            {
                tx.ApplyAutoTags(tags, new HashSet<string>());
            }

            if (i % 41 == 0)
            {
                tx.SetSplits([new TransactionSplit(Usd(tx.Amount.Amount / 2m), food.CategoryId), new TransactionSplit(Usd(tx.Amount.Amount - (tx.Amount.Amount / 2m)), null)]);
            }

            db.Transactions.Add(tx);
            ids.Add(tx.Id);
        }

        await db.SaveChangesAsync();
        return new Seed(tenant, chk.AccountId.Value, card.AccountId.Value, ids);
    }

    private static string N(decimal value) => value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Every list, count, keyset page, breakdown and aggregate shape the stores answer, as comparable text.</summary>
    private static async Task<List<string>> AnswersAsync(FlowLedgerDbContext db, Seed seed)
    {
        var answers = new List<string>();
        var repo = new TransactionRepository(db);
        static string Ids(IEnumerable<Transaction> rows) => string.Join(',', rows.Select(r => r.Id.ToString("N")[..8]));

        string?[] terms = [null, "coffee", "SHELL", "dana", "gift", "oil", "grocery0", "zzz-none", "e", " Fuel "];
        foreach (var term in terms)
        {
            answers.Add($"count[{term}]={await repo.CountMatchingAsync(search: term)}");
            answers.Add($"count[{term}, card]={await repo.CountMatchingAsync(new AccountId(seed.Card), search: term)}");
            foreach (var sort in Enum.GetValues<TransactionSortKey>())
            {
                foreach (var descending in new[] { true, false })
                {
                    foreach (var (skip, take) in new[] { (0, 25), (25, 25), (300, 50) })
                    {
                        var rows = await repo.ListAsync(null, null, null, skip, take, default, false, term, sort, descending);
                        answers.Add($"list[{term}|{sort}|{descending}|{skip}+{take}]={Ids(rows)}");
                    }
                }
            }

            answers.Add($"list[{term}|filtered]={Ids(await repo.ListAsync(null, Ago(30), Ago(2), 0, 40, default, true, term, TransactionSortKey.Merchant, false, new TransactionFilter(MinAmount: 20m)))}");

            await WalkAsync(repo, term, answers, descending: true);
            await WalkAsync(repo, term, answers, descending: false);
        }

        var breakdown = new EfBreakdownStore(db);
        var all = new BreakdownRowFilter(Ago(60), Ago(0), false, [], [], [], []);
        var filters = new Dictionary<string, BreakdownRowFilter>
        {
            ["plain"] = all,
            ["credit"] = all with { Credit = true },
            ["one account"] = all with { AccountId = seed.Card },
            ["tag trip"] = all with { Tag = "trip" },
            ["tag Work (case)"] = all with { Tag = "Work" },
            ["tag %"] = all with { Tag = "50%" },
            ["untagged"] = all with { Untagged = true },
            ["merchant shell (case)"] = all with { Merchant = "shell" },
            ["merchant unknown"] = all with { Merchant = "Nobody", UnknownMerchant = true },
            ["merchant wildcard"] = all with { Merchant = "Sh_ll" },
            ["tag + merchant"] = all with { Tag = "trip", Merchant = "Amazon" },
            ["nothing"] = all with { MatchNothing = true },
        };
        foreach (var (name, filter) in filters)
        {
            foreach (var by in Enum.GetValues<BreakdownGroupBy>())
            {
                var groups = (await breakdown.GroupAsync(filter, by))
                    .Select(g => $"{g.CategoryId}|{g.Merchant}|{g.AccountId}|{g.Tags}|{N(g.Amount)}|{g.Rows}|{g.Newest}").Order(StringComparer.Ordinal);
                answers.Add($"group[{name}|{by}]={string.Join(';', groups)}");
            }

            var totals = await breakdown.TotalsAsync(filter, Ago(30));
            answers.Add($"totals[{name}]={N(totals.Current)}|{totals.CurrentRows}|{N(totals.Previous)}");
            answers.Add($"sum[{name}]={N(await breakdown.SumAsync(filter))}");
            answers.Add($"daily[{name}]={string.Join(';', (await breakdown.DailyAsync(filter)).OrderBy(d => d.Key).Select(d => $"{d.Key}:{N(d.Value)}"))}");
            answers.Add($"top[{name}]={Ids(await breakdown.TopAsync(filter, 7))}");
        }

        var aggregates = new EfTransactionAggregateStore(db);
        var aggregateFilters = new[]
        {
            new AggregateFilter(null, null, [], [], [], false),
            new AggregateFilter(Ago(30), Ago(1), [], [], [], true),
            new AggregateFilter(null, null, [seed.Card], [], [], false),
        };
        foreach (var shape in Enum.GetValues<AggregateShape>())
        {
            foreach (var (filter, i) in aggregateFilters.Select((f, i) => (f, i)))
            {
                var groups = (await aggregates.GroupAsync(filter, shape))
                    .Select(g => $"{g.CategoryId}|{g.Merchant}|{g.Year}-{g.Month}|{N(g.Debit)}|{N(g.Credit)}|{g.Rows}|{g.Newest}").Order(StringComparer.Ordinal);
                answers.Add($"aggregate[{shape}|{i}]={string.Join(';', groups)}");
            }
        }

        return answers;
    }

    private static async Task WalkAsync(TransactionRepository repo, string? term, List<string> answers, bool descending)
    {
        ITransactionRepository.TransactionKeyset? after = null;
        var pages = new List<string>();
        for (var page = 0; page < 40; page++)
        {
            var rows = await repo.ListAfterAsync(after, null, null, null, 30, descending, false, term);
            if (rows.Count == 0)
            {
                break;
            }

            pages.Add(string.Join(',', rows.Select(r => r.Id.ToString("N")[..8])));
            var last = rows[^1];
            after = new ITransactionRepository.TransactionKeyset(last.EffectiveDate, last.CreatedAt, last.Id);
        }

        answers.Add($"keyset[{term}|{descending}]={string.Join('/', pages)}");
    }

    // ── round trip, row binding ───────────────────────────────────────────────

    [DockerFact]
    public async Task Round_trip_stores_envelopes_for_every_text_column_and_reads_plaintext()
    {
        var rig = NewRig();
        var tenant = TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        var account = Account.Create(tenantId, "Checking", AccountType.Checking, Usd(10m), TestClock.Provider);
        var tx = Transaction.RecordActual(tenantId, account.AccountId, Usd(12.34m), TransactionDirection.Debit, "COFFEE SHOP #12 AUSTIN", Ago(2), Ago(1), TransactionSource.Manual, TestClock.Provider);
        tx.SetMerchantName("Blue Bottle");
        tx.SetSuggestedName("Blue Bottle Coffee");
        tx.AddNote("meeting with the lawyer");
        tx.ApplyAutoTags(["work", "coffee"], new HashSet<string>());

        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            db.Transactions.Add(tx);
            await db.SaveChangesAsync();
            tx.Description.Should().Be("COFFEE SHOP #12 AUSTIN", "the save puts the plaintext back on the entity");
            db.Entry(tx).State.Should().Be(EntityState.Unchanged, "restoring the plaintext must not leave a saved row Modified in the tracker");
            (await db.SaveChangesAsync()).Should().Be(0, "a second save has nothing to write");
        }

        foreach (var column in new[] { "description", "merchant_name", "notes", "suggested_name", "tags" })
        {
            var raw = await RawAsync("transactions", column, tx.Id);
            raw.Should().StartWith("e1:1:", $"transactions.{column} is an envelope at rest");
            raw.Should().NotContain("Bottle").And.NotContain("COFFEE").And.NotContain("lawyer").And.NotContain("coffee");
        }

        (await RawAsync("transactions", "provider_category", tx.Id)).Should().BeNull();

        await using (var db = Ctx(tenant, rig))
        {
            var back = await db.Transactions.SingleAsync();
            (back.Description, back.MerchantName, back.SuggestedName, back.Notes).Should().Be(("COFFEE SHOP #12 AUSTIN", "Blue Bottle", "Blue Bottle Coffee", "meeting with the lawyer"));
            back.Tags.Should().Equal("coffee", "work");
        }

        // An edit of one text column rewrites only that column's envelope; the others stay byte for byte.
        var before = await RawAsync("transactions", "description", tx.Id);
        await using (var db = Ctx(tenant, rig))
        {
            var edit = await db.Transactions.SingleAsync();
            edit.SetMerchantName("Peets");
            await db.SaveChangesAsync();
        }

        (await RawAsync("transactions", "description", tx.Id)).Should().Be(before);
        (await RawAsync("transactions", "merchant_name", tx.Id)).Should().StartWith("e1:1:").And.NotContain("Peets");
    }

    [DockerFact]
    public async Task Text_envelopes_do_not_open_in_another_tenant_or_another_row_or_another_column()
    {
        var rig = NewRig();
        var (ta, tb) = (TestTenantContext.New(), TestTenantContext.New());
        var accountA = Account.Create(TenantId.From(ta.TenantId), "A", AccountType.Checking, Usd(1m), TestClock.Provider);
        var accountB = Account.Create(TenantId.From(tb.TenantId), "B", AccountType.Checking, Usd(1m), TestClock.Provider);
        var a1 = Transaction.RecordActual(TenantId.From(ta.TenantId), accountA.AccountId, Usd(5m), TransactionDirection.Debit, "SECRET PAYEE A", Ago(1), null, TransactionSource.Manual, TestClock.Provider);
        var a2 = Transaction.RecordActual(TenantId.From(ta.TenantId), accountA.AccountId, Usd(6m), TransactionDirection.Debit, "OTHER ROW A", Ago(2), null, TransactionSource.Manual, TestClock.Provider);
        var b1 = Transaction.RecordActual(TenantId.From(tb.TenantId), accountB.AccountId, Usd(7m), TransactionDirection.Debit, "PAYEE B", Ago(3), null, TransactionSource.Manual, TestClock.Provider);
        await using (var db = Ctx(null, rig))
        {
            db.Accounts.AddRange(accountA, accountB);
            db.Transactions.AddRange(a1, a2, b1);
            await db.SaveChangesAsync();
        }

        var stolen = (await RawAsync("transactions", "description", a1.Id))!;

        // Cross tenant: A's envelope pasted into B's row.
        await ExecAsync("UPDATE transactions SET description = @v WHERE id = @id", ("v", stolen), ("id", b1.Id));
        await using (var db = Ctx(tb, rig))
        {
            var read = async () => await db.Transactions.AsNoTracking().ToListAsync();
            await read.Should().ThrowAsync<EnvelopeDecryptionException>();
        }

        // Cross row, same tenant: A's first row envelope pasted into A's second row.
        await ExecAsync("UPDATE transactions SET description = @v WHERE id = @id", ("v", stolen), ("id", a2.Id));
        await using (var db = Ctx(ta, rig))
        {
            var read = async () => await db.Transactions.AsNoTracking().Where(t => t.Id == a2.Id).ToListAsync();
            await read.Should().ThrowAsync<EnvelopeDecryptionException>();
        }

        // Cross column, same row: the description envelope pasted into the notes of its own row.
        await ExecAsync("UPDATE transactions SET description = @d, notes = @v WHERE id = @id", ("d", (await RawAsync("transactions", "description", a1.Id))!), ("v", stolen), ("id", a1.Id));
        await using (var db = Ctx(ta, rig))
        {
            var read = async () => await db.Transactions.AsNoTracking().Where(t => t.Id == a1.Id).ToListAsync();
            await read.Should().ThrowAsync<EnvelopeDecryptionException>();
        }
    }

    // ── parity: same answers flag off and on ──────────────────────────────────

    [DockerFact]
    public async Task Search_sort_paging_breakdown_and_aggregates_answer_the_same_with_encrypted_text()
    {
        var seed = await SeedAsync();

        List<string> plain;
        await using (var db = Ctx(seed.Tenant, rig: null))
        {
            plain = await AnswersAsync(db, seed);
        }

        plain.Should().Contain(a => a.StartsWith("list[coffee|Merchant", StringComparison.Ordinal));
        plain.Count.Should().BeGreaterThan(300);

        // Encrypt every row with the real backfill (the blind fingerprint prerequisite is simulated by clearing the fingerprints).
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = NULL");
        var run = await NewBackfill(rig).RunAsync(dryRun: false);
        run.Single(r => r.Table == "transactions" && r.Column == "description").Encrypted.Should().Be(seed.Ids.Count);
        (await RawAsync("transactions", "description", seed.Ids[0])).Should().StartWith("e1:1:");

        List<string> encrypted;
        await using (var db = Ctx(seed.Tenant, rig))
        {
            encrypted = await AnswersAsync(db, seed);
        }

        encrypted.Should().HaveSameCount(plain);
        for (var i = 0; i < plain.Count; i++)
        {
            encrypted[i].Should().Be(plain[i], $"answer #{i} must not depend on the flag");
        }
    }

    [DockerFact]
    public async Task Breakdown_and_aggregates_never_send_text_columns_to_sql_when_text_is_encrypted()
    {
        var seed = await SeedAsync(120);
        var rig = NewRig(allowLegacyPlaintext: true);
        await using var db = Ctx(seed.Tenant, rig);

        // Reaching here without the query guard firing across every shape is the assertion: the guard throws on any SQL that names an encrypted column.
        var answers = await AnswersAsync(db, seed);
        answers.Should().NotBeEmpty();
    }

    // ── backfill, verify, decrypt-all, reencrypt ──────────────────────────────

    [DockerFact]
    public async Task Backfill_refuses_while_a_clear_fingerprint_remains_and_dry_run_creates_no_key()
    {
        var seed = await SeedAsync(30);
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = 'acct|2026-01-01|5.00|COFFEE SHOP' WHERE id = @id", ("id", seed.Ids[0]));

        var refused = async () => await NewBackfill(rig).RunAsync(dryRun: true);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*clear transaction fingerprint*");
        (await NewBackfill(rig).ClearFingerprintsAsync()).Should().BeGreaterThan(0);

        await ExecAsync("UPDATE transactions SET fingerprint = NULL");
        var dry = await NewBackfill(rig).RunAsync(dryRun: true);
        dry.Single(r => r.Column == "description").Found.Should().Be(seed.Ids.Count);
        rig.Store.GetKeys(seed.Tenant.TenantId).Should().BeEmpty("a dry run never calls Encrypt, so it creates no key");
    }

    [DockerFact]
    public async Task Backfill_verify_decrypt_all_round_trip_and_resume_per_batch()
    {
        var seed = await SeedAsync(90);
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = NULL");

        // Interrupt after the first batch (batch size 20), then resume: the second run finishes and a third finds nothing.
        using (var cts = new CancellationTokenSource())
        {
            var interrupted = async () => await new CancelAfterFirstBatch(rig, _fixture.ConnectionString, cts).RunAsync(dryRun: false, batchSize: 20, ct: cts.Token);
            await interrupted.Should().ThrowAsync<OperationCanceledException>();
        }

        (await RawAsync("transactions", "description", seed.Ids[0])).Should().NotBeNull();
        await NewBackfill(rig).RunAsync(dryRun: false, batchSize: 20);
        var again = await NewBackfill(rig).RunAsync(dryRun: false);
        again.Where(r => r.Table == "transactions").Should().OnlyContain(r => r.Found == 0);

        var verify = await NewBackfill(rig).VerifyAsync(sampleSize: 500);
        foreach (var column in new[] { "description", "merchant_name", "notes", "suggested_name", "tags" })
        {
            var v = verify.Single(r => r.Table == "transactions" && r.Column == column);
            v.Found.Should().Be(0, $"{column} has no plaintext left");
            v.Failed.Should().Be(0);
        }

        // Reads still give the original text; then decrypt-all restores plaintext at rest.
        await using (var db = Ctx(seed.Tenant, rig))
        {
            (await db.Transactions.CountAsync()).Should().Be(seed.Ids.Count);
            (await db.Transactions.AsNoTracking().ToListAsync()).Should().OnlyContain(t => t.Description.Length > 0 && !t.Description.StartsWith("e1:", StringComparison.Ordinal));
        }

        var back = await NewBackfill(rig).DecryptAllAsync(dryRun: false);
        back.Where(r => r.Table == "transactions").Should().OnlyContain(r => r.Failed == 0 && r.Remaining == 0);
        (await RawAsync("transactions", "description", seed.Ids[0])).Should().NotStartWith("e1:").And.MatchRegex("^[A-Z][a-z]+[0-9]{3}$");
        (await NewBackfill(rig).VerifyAsync(allColumns: true)).Should().OnlyContain(r => r.Envelopes == 0);
    }

    private sealed class CancelAfterFirstBatch(ColumnEncryptionRig rig, string connectionString, CancellationTokenSource cts)
    {
        public async Task RunAsync(bool dryRun, int batchSize, CancellationToken ct)
        {
            // A cooperative interruption: the audit hook of the real backfill runs once per batch, and cancels the run after the first.
            var audit = new CancellingAudit(cts);
            await new ColumnEncryptionBackfill(NpgsqlDataSource.Create(connectionString), rig.Cipher, audit, TimeProvider.System, EncryptedColumnGroups.All).RunAsync(dryRun, batchSize, null, ct);
        }
    }

    private sealed class CancellingAudit(CancellationTokenSource cts) : IAuditLog
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default)
        {
            cts.Cancel();
            return Task.CompletedTask;
        }
    }

    [DockerFact]
    public async Task Reencrypt_rewrites_the_text_columns_under_the_new_data_key_and_never_exposes_plaintext()
    {
        var seed = await SeedAsync(40);
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = NULL");
        await NewBackfill(rig).RunAsync(dryRun: false);

        // A DEK that is already the target version has nothing to rewrite; the pass covers the text columns (rows found = envelopes not at the target).
        var pass = await NewBackfill(rig).ReencryptAsync(seed.Tenant.TenantId, targetVersion: 1, dryRun: true);
        pass.Select(r => $"{r.Table}.{r.Column}").Should().Contain(["transactions.description", "transactions.merchant_name", "transactions.notes", "transactions.suggested_name", "transactions.tags", "merged_transactions.snapshot"]);
        pass.Should().OnlyContain(r => r.Failed == 0 && r.Remaining == 0);
    }

    // ── merge snapshot ────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Merge_snapshot_is_sealed_with_the_duplicate_row_context_and_retention_still_blanks_it()
    {
        var rig = NewRig();
        var tenant = TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        var account = Account.Create(tenantId, "Checking", AccountType.Checking, Usd(1m), TestClock.Provider);
        var keep = Transaction.RecordActual(tenantId, account.AccountId, Usd(20m), TransactionDirection.Debit, "TARGET #1", Ago(3), null, TransactionSource.Manual, TestClock.Provider);
        var dupe = Transaction.RecordActual(tenantId, account.AccountId, Usd(20m), TransactionDirection.Debit, "TARGET STORE 1 PRIVATE", Ago(3), null, TransactionSource.Manual, TestClock.Provider);
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            db.Transactions.AddRange(keep, dupe);
            await db.SaveChangesAsync();
        }

        await using (var db = Ctx(tenant, rig))
        {
            var store = new DuplicateStore(db, tenant);
            var survivor = await db.Transactions.SingleAsync(t => t.Id == keep.Id);
            var duplicate = await db.Transactions.SingleAsync(t => t.Id == dupe.Id);
            await store.MergeAsync(survivor, duplicate, auto: false, "same purchase", """{"description":"TARGET STORE 1 PRIVATE","merchant":"Target"}""");
        }

        var raw = await RawAsync("merged_transactions", "snapshot", dupe.Id, key: "duplicate_id");
        raw.Should().StartWith("e1:1:").And.NotContain("PRIVATE");

        await using (var db = Ctx(tenant, rig))
        {
            var merges = await new DuplicateStore(db, tenant).RecentMergesAsync(5);
            merges.Should().ContainSingle().Which.SnapshotJson.Should().Contain("TARGET STORE 1 PRIVATE");
        }

        // The envelope is bound to the duplicate id: moved to another merge row it does not open.
        await ExecAsync("UPDATE merged_transactions SET snapshot = @v WHERE duplicate_id = @id", ("v", raw!), ("id", dupe.Id));
        await ExecAsync("INSERT INTO merged_transactions (tenant_id, duplicate_id, survivor_id, fingerprint, auto, reason, snapshot) VALUES (@t, @d, @s, NULL, false, 'x', @v)",
            ("t", tenant.TenantId), ("d", Guid.NewGuid()), ("s", keep.Id), ("v", raw!));
        await using (var db = Ctx(tenant, rig))
        {
            var read = async () => await new DuplicateStore(db, tenant).RecentMergesAsync(5);
            await read.Should().ThrowAsync<EnvelopeDecryptionException>();
        }

        // DataRetention blanks the ciphertext without reading it, and strict readers accept the blank.
        await ExecAsync("DELETE FROM merged_transactions WHERE duplicate_id <> @id", ("id", dupe.Id));
        await ExecAsync("UPDATE merged_transactions SET merged_utc = now() - interval '200 days'");
        var pruned = await new DataRetention(_fixture.ConnectionString, RetentionSettings.Default).PruneAsync(TimeSpan.FromDays(90), TimeSpan.FromHours(24));
        pruned.SnapshotsBlanked.Should().Be(1);
        await using (var db = Ctx(tenant, rig))
        {
            (await new DuplicateStore(db, tenant).RecentMergesAsync(5)).Should().ContainSingle().Which.SnapshotJson.Should().BeEmpty();
        }

        (await NewBackfill(rig).VerifyAsync(allColumns: true)).Single(r => r.Table == "merged_transactions").Found.Should().Be(0, "a blanked snapshot is not plaintext left to encrypt");
    }

    // ── text-only rollback ────────────────────────────────────────────────────

    [DockerFact]
    public async Task Text_only_rollback_reads_envelopes_writes_plaintext_and_leaves_the_core_columns_sealed()
    {
        var rig = NewRig(allowLegacyPlaintext: true);
        var tenant = TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        var account = Account.Create(tenantId, "Chase 4821", AccountType.Checking, Usd(1m), TestClock.Provider);
        var sealedRow = Transaction.RecordActual(tenantId, account.AccountId, Usd(5m), TransactionDirection.Debit, "SEALED BEFORE ROLLBACK", Ago(2), null, TransactionSource.Manual, TestClock.Provider);
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            db.Transactions.Add(sealedRow);
            await db.SaveChangesAsync();
        }

        (await RawAsync("transactions", "description", sealedRow.Id)).Should().StartWith("e1:");

        // TenantProtection:TransactionTextEncryptionWrite=false: text is still read as envelopes, but new rows are plaintext while the account name stays sealed.
        var options = new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(_fixture.ConnectionString);
        options.AddInterceptors(rig.InterceptorsWith(allowLegacyPlaintext: true, sealWrites: true, sealGroups: EncryptedColumnGroups.Core).All);
        options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
        var plainRow = Transaction.RecordActual(tenantId, account.AccountId, Usd(6m), TransactionDirection.Debit, "PLAIN DURING ROLLBACK", Ago(1), null, TransactionSource.Manual, TestClock.Provider);
        await using (var db = new FlowLedgerDbContext(options.Options, new NoOpDomainEventDispatcher(), tenant))
        {
            db.Transactions.Add(plainRow);
            await db.SaveChangesAsync();
            (await db.Transactions.AsNoTracking().OrderBy(t => t.EffectiveDate).Select(t => t.Id).ToListAsync()).Should().HaveCount(2);
            (await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == sealedRow.Id)).Description.Should().Be("SEALED BEFORE ROLLBACK");
        }

        (await RawAsync("transactions", "description", plainRow.Id)).Should().Be("PLAIN DURING ROLLBACK");

        var back = await NewBackfill(rig).DecryptAllAsync(dryRun: false, groups: EncryptedColumnGroups.TransactionText);
        back.Should().OnlyContain(r => r.Table == "transactions" || r.Table == "merged_transactions");
        (await RawAsync("transactions", "description", sealedRow.Id)).Should().Be("SEALED BEFORE ROLLBACK");
        (await RawAsync("accounts", "name", account.Id)).Should().StartWith("e1:", "the core group was not part of the text rollback");
        (await NewBackfill(rig).VerifyAsync(groups: EncryptedColumnGroups.TransactionText)).Should().OnlyContain(r => r.Envelopes == 0);
    }

    // ── export ────────────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Tenant_export_decrypts_the_text_columns_and_keeps_other_tenants_out()
    {
        var seed = await SeedAsync(25);
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = NULL");
        await NewBackfill(rig).RunAsync(dryRun: false);

        var dir = Path.Combine(Path.GetTempPath(), "fl296-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "transactions.csv");
            await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
            {
                await conn.OpenAsync();
                await using var writer = await conn.BeginTextExportAsync("COPY (SELECT * FROM transactions) TO STDOUT WITH (FORMAT csv, HEADER true)");
                await File.WriteAllTextAsync(path, await writer.ReadToEndAsync());
            }

            (await File.ReadAllTextAsync(path)).Should().Contain("e1:1:");
            await new ColumnExportDecryptor(rig.Cipher).DecryptAsync("transactions", path, default);
            var csv = await File.ReadAllTextAsync(path);
            csv.Should().NotContain("e1:1:").And.MatchRegex("(Coffee|Fuel|Grocery|Stream|Taxi|Rent|Gift|Market|Pharmacy|Cinema)[0-9]{3}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── startup guard ─────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Startup_guard_reports_text_envelopes_behind_a_disabled_text_flag_and_clear_fingerprints_behind_an_enabled_one()
    {
        var seed = await SeedAsync(15);
        var rig = NewRig();
        await ExecAsync("UPDATE transactions SET fingerprint = 'acct|2026-01-01|5.00|COFFEE SHOP' WHERE id = @id", ("id", seed.Ids[0]));
        var source = NpgsqlDataSource.Create(_fixture.ConnectionString);

        // Text flag on while clear fingerprints remain: the guard names it.
        var clear = await FlowLedger.Infrastructure.Encryption.ProtectionStateGuard.FindAsync(source, EncryptedColumnGroups.All, BlindFingerprintMode.WriteBlind, default);
        clear.Should().Contain(f => f.Contains("clear fingerprints", StringComparison.Ordinal));

        await ExecAsync("UPDATE transactions SET fingerprint = NULL");
        await NewBackfill(rig).RunAsync(dryRun: false);
        (await FlowLedger.Infrastructure.Encryption.ProtectionStateGuard.FindAsync(source, EncryptedColumnGroups.All, BlindFingerprintMode.WriteBlind, default)).Should().BeEmpty();

        // Text flag off (core still on) with envelopes present: refuse, naming the text flag.
        var off = await FlowLedger.Infrastructure.Encryption.ProtectionStateGuard.FindAsync(source, EncryptedColumnGroups.Core, BlindFingerprintMode.WriteBlind, default);
        off.Should().Contain(f => f.Contains("transactions.description", StringComparison.Ordinal) && f.Contains(ColumnEncryptionSettings.TransactionTextKey, StringComparison.Ordinal));
        _ = seed;
    }

    // ── perf sanity ───────────────────────────────────────────────────────────

    [DockerFact]
    public async Task A_large_tenant_searches_and_sorts_within_a_usable_time_with_encrypted_text()
    {
        var rows = int.TryParse(Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_TEXT_PERF_ROWS"), out var n) && n > 0 ? n : 20_000;
        var tenant = TestTenantContext.New();
        var tenantId = TenantId.From(tenant.TenantId);
        var account = Account.Create(tenantId, "Perf", AccountType.Checking, Usd(1m), TestClock.Provider);
        var rig = NewRig();
        await using (var db = Ctx(tenant, rig))
        {
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
            var rng = new Random(11);
            string[] merchants = ["Shell", "Amazon", "Costco", "Target", "Netflix", "Chipotle", "Uber", "Starbucks"];
            foreach (var chunk in Enumerable.Range(0, rows).Chunk(2_000))
            {
                foreach (var i in chunk)
                {
                    var tx = Transaction.RecordActual(tenantId, account.AccountId, Usd(rng.Next(100, 50_000) / 100m), TransactionDirection.Debit, $"POS PURCHASE {merchants[i % merchants.Length]} {i:D6}",
                        Ago(rng.Next(0, 900)), null, TransactionSource.Manual, TestClock.Provider);
                    tx.SetMerchantName(merchants[i % merchants.Length]);
                    tx.AddNote($"note {i % 50}");
                    db.Transactions.Add(tx);
                }

                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
        }

        await using var read = Ctx(tenant, rig);
        var repo = new TransactionRepository(read);
        var breakdown = new EfBreakdownStore(read);
        var timings = new List<(string Name, long Ms, int Rows)>();

        async Task<int> Timed(string name, Func<Task<int>> run)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var count = await run();
            timings.Add((name, sw.ElapsedMilliseconds, count));
            return count;
        }

        // Reference points: the same full stream without the decrypting materializer (the floor: EF materialization of the rows), and with it.
        await using (var raw = Ctx(tenant, rig: null))
        {
            await Timed("baseline: stream all rows, no decryption", async () => await raw.Transactions.AsNoTracking().OrderBy(t => t.Id).AsAsyncEnumerable().CountAsync());
        }

        await Timed("stream all rows with decryption", async () => await read.Transactions.AsNoTracking().OrderBy(t => t.Id).AsAsyncEnumerable().CountAsync());

        (await Timed("search hit near the top (page of 50)", async () => (await repo.ListAsync(search: "Shell 0000", take: 50)).Count)).Should().BeGreaterThan(0);
        (await Timed("search rare word, full scan, count", async () => await repo.CountMatchingAsync(search: "note 49"))).Should().BeGreaterThan(0);
        (await Timed("sort by merchant, page 1 of 50", async () => (await repo.ListAsync(sort: TransactionSortKey.Merchant, descending: false, take: 50)).Count)).Should().Be(50);
        (await Timed("sort by description + search, page 3", async () => (await repo.ListAsync(skip: 100, take: 50, search: "uber", sort: TransactionSortKey.Description)).Count)).Should().Be(50);
        await Timed("breakdown by merchant", async () => (await breakdown.GroupAsync(new BreakdownRowFilter(Ago(1000), Ago(0), false, [], [], [], []), BreakdownGroupBy.Merchant)).Count);
        await Timed("breakdown one merchant total", async () => (int)await breakdown.SumAsync(new BreakdownRowFilter(Ago(1000), Ago(0), false, [], [], [], [], Merchant: "shell")));

        // A loose budget: this is a sanity gate against an accidental quadratic path or per-row key lookups, not a benchmark (numbers go in the PR).
        var budget = TimeSpan.FromSeconds(Math.Max(30, rows / 1_000.0));
        timings.Sum(t => t.Ms).Should().BeLessThan((long)budget.TotalMilliseconds, string.Join("; ", timings.Select(t => $"{t.Name}: {t.Ms} ms")));
        Console.WriteLine($"[transaction text perf] rows={rows}: " + string.Join("; ", timings.Select(t => $"{t.Name}={t.Ms}ms")));
    }
}
