using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Imports;
using FlowLedger.Application.Tests.Fakes;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Features.Imports;

/// <summary>
/// ADR 0023 P4 follow-up: CSV import dedupe across the clear and blind fingerprint forms. The same file imported in either order, under either
/// stage, adds nothing the second time, and the stored value never carries the description once the blind stage is on.
/// </summary>
public sealed class ImportBlindFingerprintTests
{
    private static readonly TenantId Tenant = TenantId.From(FakeTenantContext.DefaultTenantId);
    private static readonly Currency Usd = new("USD");

    private static readonly IFingerprintProtector Clear = PassthroughFingerprintProtector.Instance;
    private static readonly IFingerprintProtector ReadBoth = new FakeBlindFingerprintProtector(writeBlind: false);
    private static readonly IFingerprintProtector WriteBlind = new FakeBlindFingerprintProtector(writeBlind: true);

    private readonly FakeTransactionRepository _txRepo = new();
    private readonly FakeAccountRepository _acctRepo = new();
    private readonly FakePlannedOccurrenceRepository _occRepo = new();
    private readonly Account _account;

    public ImportBlindFingerprintTests()
    {
        _account = Account.Create(Tenant, "Checking", AccountType.Checking, new Money(1000m, Usd), FlowLedger.TestSupport.TestClock.Provider);
        _acctRepo.AddAsync(_account).GetAwaiter().GetResult();
    }

    private Task<ImportSummaryDto> ImportAsync(IFingerprintProtector protector, string csv, CsvColumnMapping? mapping = null)
    {
        var handler = new ImportTransactionsHandler(
            _txRepo, _acctRepo, _occRepo, new FakeTenantContext(), new MatchingEngine(_occRepo), FlowLedger.TestSupport.TestClock.Provider, fingerprints: protector);
        return handler.HandleAsync(new ImportTransactionsCommand(_account.Id, csv, mapping ?? new CsvColumnMapping(0, 1, 2)));
    }

    private const string File = "Date,Amount,Description\n2024-01-10,-50.00,Groceries\n2024-01-11,-30.00,Coffee Shop\n2024-01-11,-30.00,Coffee Shop";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Reimporting_the_same_file_adds_nothing_whichever_forms_the_two_imports_store(bool firstBlind, bool secondBlind)
    {
        var first = firstBlind ? WriteBlind : Clear;
        // The second import runs in a stage that reads both forms (WriteBlind), or in the clear-writing read-both stage.
        var second = secondBlind ? WriteBlind : ReadBoth;

        (await ImportAsync(first, File)).ImportedCount.Should().Be(3);
        var again = await ImportAsync(second, File);

        again.ImportedCount.Should().Be(0);
        again.DuplicateCount.Should().Be(3);
        _txRepo.All.Should().HaveCount(3);
    }

    [Fact]
    public async Task The_blind_stage_stores_no_description_in_the_fingerprint_and_keeps_repeated_rows_distinct()
    {
        await ImportAsync(WriteBlind, File);

        var stored = _txRepo.All.Select(t => t.Fingerprint!.Value).ToList();
        stored.Should().OnlyContain(v => v.StartsWith("b1:", StringComparison.Ordinal));
        stored.Should().OnlyContain(v => !v.Contains("COFFEE", StringComparison.OrdinalIgnoreCase) && !v.Contains('|'));
        stored.Distinct().Should().HaveCount(3, "two identical same-day rows are genuine repeats and keep their occurrence ordinal");
    }

    [Fact]
    public async Task A_surplus_row_is_still_inserted_after_the_old_rows_were_stored_in_the_other_form()
    {
        await ImportAsync(Clear, File);

        var more = await ImportAsync(WriteBlind, File + "\n2024-01-11,-30.00,Coffee Shop");

        more.ImportedCount.Should().Be(1, "only the genuine fourth repeat is new");
        _txRepo.All.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_bank_id_row_is_a_duplicate_of_the_same_transaction_imported_earlier_under_the_description_fingerprint_in_the_other_form()
    {
        var mapping = new CsvColumnMapping(0, 1, 2, ProviderIdColumnIndex: 3);
        await ImportAsync(Clear, "Date,Amount,Description,Id\n2024-01-10,-50.00,Groceries,", mapping);
        _txRepo.All.Should().ContainSingle();

        var again = await ImportAsync(WriteBlind, "Date,Amount,Description,Id\n2024-01-10,-50.00,Groceries,FIT-9", mapping);

        again.ImportedCount.Should().Be(0, "the legacy description fingerprint of the id-anchored row matches the stored clear row (#128)");
    }

    [Fact]
    public async Task A_provider_anchored_row_is_marked_as_such_in_the_blind_form()
    {
        var mapping = new CsvColumnMapping(0, 1, 2, ProviderIdColumnIndex: 3);

        await ImportAsync(WriteBlind, "Date,Amount,Description,Id\n2024-01-10,-50.00,Groceries,FIT-9", mapping);

        var fp = _txRepo.All.Single().Fingerprint!;
        fp.Value.Should().StartWith("b1p:");
        fp.IsProviderAnchored.Should().BeTrue("duplicate detection must still tell bank-identified rows from description-only ones");
    }
}
