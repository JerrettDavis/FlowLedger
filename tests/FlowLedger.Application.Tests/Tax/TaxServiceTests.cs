using FlowLedger.Application.Features.Tax;
using FlowLedger.Application.Tests.Fakes;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

/// <summary>How the ledger is read: what counts as income, what counts as tax already paid, and the withholding warning.</summary>
public sealed class TaxServiceTests
{
    private static readonly Currency Usd = new("USD");
    private static readonly TenantId Tenant = TenantId.From(FakeTenantContext.DefaultTenantId);
    private static readonly DateTimeOffset YearEnd = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Ledger
    {
        private readonly FakeAccountRepository _accounts = new();
        private readonly FakeTransactionRepository _txs = new();
        private readonly FakeCategoryRepository _categories = new();
        private Account? _account;

        public async Task AddAsync(decimal amount, TransactionDirection dir, string desc, DateOnly date, string? categoryPath = null)
        {
            if (_account is null)
            {
                _account = Account.Create(Tenant, "Checking", AccountType.Checking, new Money(0m, Usd), FlowLedger.TestSupport.TestClock.Provider);
                await _accounts.AddAsync(_account);
            }

            var tx = Transaction.RecordActual(Tenant, _account.AccountId, new Money(amount, Usd), dir, desc, date, date,
                TransactionSource.CsvImport, FlowLedger.TestSupport.TestClock.Provider);
            if (categoryPath is not null)
            {
                var category = _categories.All.FirstOrDefault(c => c.Path.Value == categoryPath);
                if (category is null)
                {
                    category = Category.Create(Tenant, new CategoryPath(categoryPath), categoryPath.Split('/')[^1]);
                    await _categories.AddAsync(category);
                }

                tx.Categorize(CategoryId.From(category.Id));
            }

            await _txs.AddAsync(tx);
        }

        public TaxService Service() => new(_txs, _accounts, _categories, new FixedTime(YearEnd));
    }

    private static readonly TaxEstimateRequest Blank = new(2026, FilingStatus.Single, null, null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task Deposits_are_income_but_a_tax_refund_is_not_and_federal_debits_count_as_paid()
    {
        var l = new Ledger();
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 6, 1));
        await l.AddAsync(900m, TransactionDirection.Credit, "IRS refund", new DateOnly(2026, 4, 1), "Taxes/Federal Tax");
        await l.AddAsync(1_200m, TransactionDirection.Debit, "IRS payment", new DateOnly(2026, 6, 15), "Taxes/Federal Tax");
        await l.AddAsync(300m, TransactionDirection.Debit, "State payment", new DateOnly(2026, 6, 15), "Taxes/State Tax");

        var r = await l.Service().EstimateAsync(Blank);

        r.Ledger.IncomeToDate.Should().Be(10_000m);
        r.Ledger.FederalTaxPaid.Should().Be(1_200m);
        r.Ledger.StateTaxPaid.Should().Be(300m);
        r.Inputs.Wages.Should().Be(10_000m);
        r.Inputs.FederalPaidToDate.Should().Be(1_200m);
        r.IncomeFromLedger.Should().BeTrue();
        r.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Wages_without_any_federal_payment_warn_that_withholding_is_missing()
    {
        var l = new Ledger();
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));

        var r = await l.Service().EstimateAsync(Blank);

        r.Warnings.Should().ContainSingle().Which.Should().Contain("withholding");
    }

    [Fact]
    public async Task Entering_paid_to_date_silences_the_warning_and_overrides_the_ledger()
    {
        var l = new Ledger();
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));

        var r = await l.Service().EstimateAsync(Blank with { FederalPaidToDate = 9_000m });

        r.Warnings.Should().BeEmpty();
        r.Inputs.FederalPaidToDate.Should().Be(9_000m);
    }

    [Fact]
    public async Task Typed_income_replaces_the_ledger_income()
    {
        var l = new Ledger();
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));

        var r = await l.Service().EstimateAsync(Blank with { Wages = 120_000m });

        r.Inputs.Wages.Should().Be(120_000m);
        r.IncomeFromLedger.Should().BeFalse();
    }
}
