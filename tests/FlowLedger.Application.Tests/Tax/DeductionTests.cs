using FlowLedger.Application.Features.Tax;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

public class DeductionTests
{
    private static readonly DateOnly Nov30 = new(2026, 11, 30);

    private static TaxInputs In(
        FilingStatus status = FilingStatus.Single, decimal wages = 0, decimal itemized = 0, int age65 = 0, ItemizedCandidates? c = null) =>
        new(2026, status, wages, 0, 0, 0, 0, itemized, 0, 0, 0, null, age65, c);

    [Theory]
    [InlineData("Gifts & Donations/Charity", "Charity")]
    [InlineData("Gifts & Donations/Gift", "None")]
    [InlineData("Giving/Church Donations", "Charity")]
    [InlineData("Health/Medical", "Medical")]
    [InlineData("Health & Fitness/Dentist", "Medical")]
    [InlineData("Medical/Dental", "Medical")]
    [InlineData("Health & Fitness/Gym", "None")]
    [InlineData("Housing/Mortgage Interest", "MortgageInterest")]
    [InlineData("Housing/Mortgage", "None")]
    [InlineData("Taxes/Property Tax", "PropertyTax")]
    [InlineData("Taxes/State Tax", "StateLocalIncomeTax")]
    [InlineData("Taxes/Sales Tax", "SalesTax")]
    [InlineData("Taxes/Federal Tax", "None")]
    [InlineData("Food/Groceries", "None")]
    [InlineData("Uncategorized", "None")]
    [InlineData("Business/Financial Advice", "BusinessExpense")]
    [InlineData("Business/Anything The User Creates", "BusinessExpense")]
    [InlineData("Business Services/Legal", "BusinessExpense")]
    [InlineData("Businesslike/Thing", "None")]
    public void Categories_map_to_the_deduction_they_can_support(string path, string expected) =>
        DeductionEstimator.Classify(path).ToString().Should().Be(expected);

    [Fact]
    public void Business_spend_is_totaled_separately_and_never_feeds_itemized_deductions()
    {
        var e = DeductionEstimator.Estimate([("Business/Financial Advice", 6_000m), ("Business Services/Legal", 250.5m), ("Business/Meals", -40m), ("Food/Groceries", 99m)]);

        e.BusinessExpenses.Should().Be(6_250.5m);
        e.Sources.Should().OnlyContain(s => s.Kind == "BusinessExpense");
        e.Candidates.Should().Be(new ItemizedCandidates(0, 0, 0, 0));
    }

    [Fact]
    public void Estimate_sums_by_kind_and_ignores_sales_tax_when_income_tax_was_paid()
    {
        var e = DeductionEstimator.Estimate(
        [
            ("Gifts & Donations/Charity", 100m), ("Giving/Church Donations", 250m), ("Taxes/Property Tax", 4_000m),
            ("Taxes/State Tax", 1_000m), ("Taxes/Sales Tax", 700m), ("Food/Groceries", 9_999m), ("Health/Medical", 300m),
        ]);

        e.Candidates.Charity.Should().Be(350m);
        e.Candidates.StateLocalTaxes.Should().Be(5_000m);
        e.Candidates.Medical.Should().Be(300m);
        e.Sources.Should().NotContain(s => s.Kind == "SalesTax");
        e.Sources.Should().Contain(s => s.CategoryPath == "Giving/Church Donations" && s.Amount == 250m);
    }

    [Fact]
    public void Sales_tax_counts_when_no_income_tax_was_paid()
    {
        var e = DeductionEstimator.Estimate([("Taxes/Sales Tax", 700m), ("Taxes/Property Tax", 3_000m)]);

        e.Candidates.StateLocalTaxes.Should().Be(3_700m);
    }

    [Fact]
    public void Itemized_categories_beat_the_standard_deduction_when_larger()
    {
        // 12,000 + 8,000 SALT + 5,000 charity + (9,000 medical - 7.5% of 100,000) = 26,500.
        var e = TaxEngine.Estimate(In(wages: 100_000m, c: new ItemizedCandidates(12_000m, 8_000m, 5_000m, 9_000m)), Nov30);

        e.Itemizing.Should().BeTrue();
        e.Deduction.Should().Be(26_500m);
        e.TaxableIncome.Should().Be(73_500m);
        e.IncomeTax.Should().Be(10_882m);
        e.ItemizedBreakdown.Select(l => l.Label).Should().Contain(["Mortgage interest", "State and local taxes", "Charitable gifts", "Medical expenses above 7.5% of AGI"]);
    }

    [Fact]
    public void Small_category_totals_leave_the_standard_deduction_in_place()
    {
        var e = TaxEngine.Estimate(In(wages: 100_000m, c: new ItemizedCandidates(0m, 3_000m, 1_000m, 0m)), Nov30);

        e.Itemizing.Should().BeFalse();
        e.Deduction.Should().Be(16_100m);
        e.ItemizedBreakdown.Should().HaveCount(2);
    }

    [Fact]
    public void State_and_local_taxes_are_capped_and_the_cap_phases_down_for_high_income()
    {
        var capped = TaxEngine.Estimate(In(wages: 100_000m, c: new ItemizedCandidates(0m, 60_000m, 0m, 0m)), Nov30);
        capped.Deduction.Should().Be(40_400m);
        capped.ItemizedBreakdown.Single().Note.Should().Contain("capped");

        // 40,400 - 30% of (700,000 - 505,000) is below the floor, so the floor of 10,000 applies.
        var rich = TaxEngine.Estimate(In(wages: 700_000m, c: new ItemizedCandidates(0m, 50_000m, 0m, 0m)), Nov30);
        rich.Deduction.Should().Be(16_100m);
        rich.ItemizedBreakdown.Single().Amount.Should().Be(10_000m);
    }

    [Fact]
    public void Medical_below_the_agi_floor_adds_nothing()
    {
        var e = TaxEngine.Estimate(In(wages: 100_000m, c: new ItemizedCandidates(0m, 0m, 0m, 5_000m)), Nov30);

        e.ItemizedBreakdown.Single().Amount.Should().Be(0m);
        e.Itemizing.Should().BeFalse();
    }

    [Fact]
    public void A_typed_itemized_total_replaces_the_category_estimate()
    {
        var e = TaxEngine.Estimate(In(wages: 100_000m, itemized: 30_000m, c: new ItemizedCandidates(12_000m, 8_000m, 5_000m, 9_000m)), Nov30);

        e.Deduction.Should().Be(30_000m);
        e.ItemizedBreakdown.Should().ContainSingle().Which.Label.Should().Contain("you entered");
    }

    [Fact]
    public void Taxpayers_aged_65_or_over_get_the_additional_standard_deduction()
    {
        var single = TaxEngine.Estimate(In(wages: 50_000m, age65: 1), Nov30);
        single.AdditionalStandardDeduction.Should().Be(2_050m);
        single.Deduction.Should().Be(18_150m);
        single.TaxableIncome.Should().Be(31_850m);

        var couple = TaxEngine.Estimate(In(FilingStatus.MarriedFilingJointly, wages: 90_000m, age65: 2), Nov30);
        couple.AdditionalStandardDeduction.Should().Be(3_300m);
        couple.Deduction.Should().Be(35_500m);
    }
}
