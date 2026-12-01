using FlowLedger.Application.Features.Tax;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

/// <summary>The business income (QBI) deduction, the child and dependent care credit, and the prior-year-AGI safe-harbor test. Synthetic figures, hand-computed.</summary>
public class CreditsAndQbiTests
{
    private static readonly DateOnly Jan2 = new(2026, 1, 2);

    private static TaxInputs In(
        FilingStatus status = FilingStatus.Single, decimal wages = 0, decimal se = 0, int kids = 0, decimal care = 0,
        decimal? prior = null, decimal? priorAgi = null) =>
        new(2026, status, wages, 0, se, 0, 0, 0, kids, 0, 0, prior, 0, null, care, priorAgi);

    [Fact]
    public void Qbi_and_care_credit_reduce_tax_for_a_married_couple_with_side_income()
    {
        // 2026 MFJ: SE tax 9,235 x 2.9% = 267.815 (wages already above the Social Security base); half = 133.9075.
        // AGI 209,866.0925; taxable before QBI 177,666.0925; QBI = 20% x 9,866.0925 = 1,973.2185; taxable 175,692.874.
        // Tax 2,480 + 9,120 + 22% x 74,892.874 = 28,076.43; less 600 care credit (20% of 3,000) and 2,200 child credit.
        var e = TaxEngine.Estimate(In(FilingStatus.MarriedFilingJointly, wages: 200_000m, se: 10_000m, kids: 1, care: 8_000m), Jan2);

        e.QbiDeduction.Should().Be(1_973.22m);
        e.DependentCareCredit.Should().Be(600m);
        e.ChildTaxCredit.Should().Be(2_200m);
        e.TaxableIncome.Should().Be(175_692.87m);
        e.IncomeTax.Should().Be(25_276.43m);
        e.Lines[0].Note.Should().Contain("child and dependent care credit").And.Contain("business income deduction");
    }

    [Fact]
    public void Qbi_is_left_out_above_the_threshold_with_a_note()
    {
        var e = TaxEngine.Estimate(In(wages: 400_000m, se: 50_000m), Jan2);

        e.QbiDeduction.Should().Be(0m);
        e.Assumptions.Should().Contain(a => a.Contains("above the threshold"));
    }

    [Fact]
    public void Qbi_is_zero_without_self_employment_profit_or_taxable_income()
    {
        TaxEngine.Estimate(In(wages: 100_000m), Jan2).QbiDeduction.Should().Be(0m);
        TaxEngine.Estimate(In(se: 10_000m), Jan2).QbiDeduction.Should().Be(0m); // below the standard deduction: nothing taxable
    }

    [Fact]
    public void Care_credit_uses_the_higher_rate_at_low_income_and_cannot_exceed_the_tax()
    {
        // AGI 25,000: rate 35% - 5 points = 30% of 3,000 = 900, but tax before credits is only 890.
        var e = TaxEngine.Estimate(In(wages: 25_000m, kids: 1, care: 3_000m), Jan2);

        e.DependentCareCredit.Should().Be(890m);
        e.ChildTaxCredit.Should().Be(0m);
        e.IncomeTax.Should().Be(0m);
    }

    [Fact]
    public void Care_credit_caps_costs_at_6000_for_two_children_and_floors_the_rate_at_20_percent()
    {
        var e = TaxEngine.Estimate(In(FilingStatus.MarriedFilingJointly, wages: 150_000m, kids: 2, care: 10_000m), Jan2);

        e.DependentCareCredit.Should().Be(1_200m);
    }

    [Fact]
    public void Care_credit_is_not_available_when_married_filing_separately_or_without_children()
    {
        TaxEngine.Estimate(In(FilingStatus.MarriedFilingSeparately, wages: 90_000m, kids: 1, care: 3_000m), Jan2).DependentCareCredit.Should().Be(0m);
        TaxEngine.Estimate(In(wages: 90_000m, kids: 0, care: 3_000m), Jan2).DependentCareCredit.Should().Be(0m);
    }

    [Fact]
    public void Prior_year_agi_decides_the_110_percent_safe_harbor()
    {
        // This year's tax is large, so the prior-year figure binds; last year's AGI picks 100% or 110%.
        TaxEngine.Estimate(In(wages: 400_000m, prior: 50_000m, priorAgi: 100_000m), Jan2).SafeHarborRequired.Should().Be(50_000m);
        TaxEngine.Estimate(In(wages: 400_000m, prior: 50_000m, priorAgi: 200_000m), Jan2).SafeHarborRequired.Should().Be(55_000m);
    }

    [Fact]
    public void Missing_prior_year_agi_is_called_out_as_an_assumption()
    {
        TaxEngine.Estimate(In(wages: 100_000m, prior: 9_000m), Jan2).Assumptions.Should().Contain(a => a.Contains("enter last year's AGI"));
        TaxEngine.Estimate(In(wages: 100_000m, prior: 9_000m, priorAgi: 80_000m), Jan2).Assumptions.Should().Contain(a => a.Contains("100%"));
    }
}
