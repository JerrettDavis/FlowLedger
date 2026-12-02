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

    private sealed class FakeProfiles : ITaxProfileStore
    {
        public TaxProfile? Saved { get; private set; }

        public Task<TaxProfile?> GetAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(Saved);

        public Task SaveAsync(Guid tenantId, TaxProfile profile, CancellationToken ct = default)
        {
            Saved = profile;
            return Task.CompletedTask;
        }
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

        public TaxService Service(ITaxProfileStore profiles) =>
            new(_txs, _accounts, _categories, new FixedTime(YearEnd), profiles, new FakeTenantContext());
    }

    private static readonly TaxEstimateRequest Blank = new(2026, FilingStatus.Single, null, null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task Business_expenses_reduce_self_employment_profit_and_carry_a_deductibility_caveat()
    {
        var svc = new Ledger().Service();
        var without = await svc.EstimateAsync(Blank with { Wages = 100_000m, SelfEmploymentNetIncome = 10_000m });
        var with = await svc.EstimateAsync(Blank with { Wages = 100_000m, SelfEmploymentNetIncome = 10_000m, BusinessExpenses = 6_000m });

        with.Inputs.SelfEmploymentNetIncome.Should().Be(4_000m);
        with.Estimate.SelfEmploymentTax.Should().BeLessThan(without.Estimate.SelfEmploymentTax);
        with.Estimate.FederalLiability.Should().BeLessThan(without.Estimate.FederalLiability);
        with.Estimate.Assumptions.Should().Contain(a => a.Contains("personal investment advice"));
        without.Estimate.Assumptions.Should().NotContain(a => a.Contains("personal investment advice"));
    }

    [Fact]
    public async Task Business_expenses_alone_do_not_switch_income_away_from_the_ledger()
    {
        var ledger = new Ledger();
        await ledger.AddAsync(5_000m, TransactionDirection.Credit, "Payroll", new DateOnly(2026, 6, 1));

        var r = await ledger.Service().EstimateAsync(Blank with { BusinessExpenses = 1_000m });

        r.IncomeFromLedger.Should().BeTrue();
        r.Inputs.Wages.Should().Be(5_000m);
    }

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

    [Fact]
    public async Task Charity_and_property_tax_categories_feed_the_itemized_estimate_including_user_created_ones()
    {
        var l = new Ledger();
        await l.AddAsync(10_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));
        await l.AddAsync(3_000m, TransactionDirection.Debit, "Church", new DateOnly(2026, 4, 1), "Giving/Church Donations");
        await l.AddAsync(2_000m, TransactionDirection.Debit, "Red Cross", new DateOnly(2026, 5, 1), "Gifts & Donations/Charity");
        await l.AddAsync(6_000m, TransactionDirection.Debit, "County", new DateOnly(2026, 6, 1), "Taxes/Property Tax");
        await l.AddAsync(1_200m, TransactionDirection.Debit, "Groceries", new DateOnly(2026, 6, 2), "Food/Groceries");

        var r = await l.Service().EstimateAsync(Blank with { Wages = 100_000m });

        r.Deductions.Candidates.Charity.Should().Be(5_000m);
        r.Deductions.Candidates.StateLocalTaxes.Should().Be(6_000m);
        r.Deductions.Sources.Select(x => x.CategoryPath).Should().Contain(["Giving/Church Donations", "Gifts & Donations/Charity", "Taxes/Property Tax"]);
        r.Estimate.Deduction.Should().Be(16_100m);   // 11,000 itemizable is below the standard deduction
        r.Estimate.Itemizing.Should().BeFalse();
    }

    [Fact]
    public async Task Saved_profile_supplies_filing_status_children_and_state_rate_unless_the_request_overrides_them()
    {
        var l = new Ledger();
        var profiles = new FakeProfiles();
        await profiles.SaveAsync(FakeTenantContext.DefaultTenantId, new TaxProfile(FilingStatus.HeadOfHousehold, 4.5m, 2, 1, 7_000m));

        var fromProfile = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = null, Wages = 80_000m });
        fromProfile.Inputs.FilingStatus.Should().Be(FilingStatus.HeadOfHousehold);
        fromProfile.Inputs.QualifyingChildren.Should().Be(2);
        fromProfile.Inputs.StateRatePercent.Should().Be(4.5m);
        fromProfile.Inputs.Age65Count.Should().Be(1);
        fromProfile.Inputs.PriorYearTotalTax.Should().Be(7_000m);
        fromProfile.ProfileSaved.Should().BeTrue();

        var overridden = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = FilingStatus.Single, QualifyingChildren = 0, Wages = 80_000m });
        overridden.Inputs.FilingStatus.Should().Be(FilingStatus.Single);
        overridden.Inputs.QualifyingChildren.Should().Be(0);
    }

    [Fact]
    public async Task Without_a_saved_profile_the_defaults_apply()
    {
        var r = await new Ledger().Service(new FakeProfiles()).EstimateAsync(Blank with { FilingStatus = null, Wages = 1_000m });

        r.ProfileSaved.Should().BeFalse();
        r.Profile.Should().Be(TaxProfile.Default);
    }

    [Fact]
    public async Task Saving_and_reading_the_profile_round_trips()
    {
        var profiles = new FakeProfiles();
        var service = new Ledger().Service(profiles);

        await service.SaveProfileAsync(new TaxProfile(FilingStatus.MarriedFilingJointly, 3m, 1, 0, null));

        (await service.GetProfileAsync()).FilingStatus.Should().Be(FilingStatus.MarriedFilingJointly);
    }

    private static TaxProfile Expected(decimal? withholding = 20_000m) =>
        new(FilingStatus.MarriedFilingJointly, 0m, 1, 0, null, 6_000m, 150_000m, 200_000m, 10_000m, 5_000m, 100m, withholding);

    [Fact]
    public async Task Expected_income_in_the_profile_beats_ledger_deposits_and_a_typed_value_beats_the_profile()
    {
        var l = new Ledger();
        await l.AddAsync(5_000m, TransactionDirection.Credit, "Paycheck", new DateOnly(2026, 3, 1));
        var profiles = new FakeProfiles();
        await profiles.SaveAsync(FakeTenantContext.DefaultTenantId, Expected());

        var fromProfile = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = null });
        fromProfile.Inputs.Wages.Should().Be(200_000m);
        fromProfile.Inputs.PreTaxRetirement.Should().Be(10_000m);
        fromProfile.Inputs.SelfEmploymentNetIncome.Should().Be(5_000m);
        fromProfile.Inputs.OtherOrdinaryIncome.Should().Be(100m);
        fromProfile.Inputs.DependentCareExpenses.Should().Be(6_000m);
        fromProfile.Inputs.PriorYearAgi.Should().Be(150_000m);
        fromProfile.IncomeFromLedger.Should().BeFalse();
        fromProfile.Estimate.Assumptions.Should().Contain(a => a.Contains("tax profile's expected annual figures"));

        var typed = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = null, Wages = 90_000m });
        typed.Inputs.Wages.Should().Be(90_000m);
        typed.Inputs.SelfEmploymentNetIncome.Should().Be(5_000m);   // still the profile's, since only wages were typed
    }

    [Fact]
    public async Task Expected_withholding_counts_as_paid_in_proportion_to_the_year_and_silences_the_warning()
    {
        var l = new Ledger();
        var profiles = new FakeProfiles();
        await profiles.SaveAsync(FakeTenantContext.DefaultTenantId, Expected(withholding: 36_500m));

        // The test clock sits on 31 Dec, so the whole year has elapsed.
        var full = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = null });
        full.Inputs.FederalPaidToDate.Should().Be(36_500m);
        full.Warnings.Should().BeEmpty();

        var typed = await l.Service(profiles).EstimateAsync(Blank with { FilingStatus = null, FederalPaidToDate = 1_000m });
        typed.Inputs.FederalPaidToDate.Should().Be(1_000m);
    }

    [Theory]
    [InlineData(2025, 2026, 1, 1, 1.0)]    // a finished year
    [InlineData(2027, 2026, 6, 15, 0.0)]   // a future year
    [InlineData(2026, 2026, 7, 2, 0.5)]    // day 183 of 365
    public void Year_fraction_is_the_share_of_the_tax_year_that_has_elapsed(int year, int ty, int tm, int td, double expected) =>
        ((double)TaxService.YearFraction(year, new DateOnly(ty, tm, td))).Should().BeApproximately(expected, 0.01);

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(21, 0, 0)]
    public void Profile_validation_rejects_out_of_range_values(int children, int age65, int _)
    {
        new TaxProfile(FilingStatus.Single, 0m, children, age65, null).Validate().Should().NotBeNull();
        new TaxProfile(FilingStatus.Single, 25m, 0, 0, null).Validate().Should().NotBeNull();
        new TaxProfile(FilingStatus.Single, 0m, 0, 3, null).Validate().Should().NotBeNull();
        new TaxProfile(FilingStatus.Single, 5m, 2, 1, 0m).Validate().Should().BeNull();
        new TaxProfile(FilingStatus.Single, 5m, 0, 0, null, ExpectedWages: -5m).Validate()!.Value.Field.Should().Be("expectedWages");
        new TaxProfile(FilingStatus.Single, 5m, 0, 0, null, DependentCareExpenses: 2_000_000m).Validate()!.Value.Field.Should().Be("dependentCareExpenses");
        new TaxProfile(FilingStatus.Single, 5m, 0, 0, null, ExpectedSelfEmploymentProfit: -4_000m).Validate().Should().BeNull();
    }
}
