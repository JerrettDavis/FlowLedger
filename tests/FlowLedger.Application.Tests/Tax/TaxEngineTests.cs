using FlowLedger.Application.Features.Tax;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

public class TaxEngineTests
{
    private static readonly DateOnly Nov30 = new(2026, 11, 30);

    private static TaxInputs In(
        FilingStatus status = FilingStatus.Single, int year = 2026, decimal wages = 0, decimal se = 0, decimal other = 0,
        decimal gains = 0, decimal itemized = 0, int kids = 0, decimal state = 0, decimal paid = 0, decimal? prior = null, decimal deferrals = 0) =>
        new(year, status, wages, deferrals, se, other, gains, itemized, kids, state, paid, prior);

    [Fact]
    public void Single_wages_use_standard_deduction_and_marginal_brackets()
    {
        // 100,000 - 16,100 = 83,900 taxable: 1,240 + 4,560 + 22% of 33,500 (7,370).
        var e = TaxEngine.Estimate(In(wages: 100_000m), Nov30);

        e.TaxableIncome.Should().Be(83_900m);
        e.IncomeTax.Should().Be(13_170m);
        e.MarginalRate.Should().Be(0.22m);
        e.FicaWithheld.Should().Be(7_650m);
        e.Itemizing.Should().BeFalse();
    }

    [Fact]
    public void Self_employment_tax_uses_92_35_percent_and_half_is_deductible()
    {
        var e = TaxEngine.Estimate(In(se: 100_000m), Nov30);

        e.SelfEmploymentTax.Should().Be(14_129.55m);
        // AGI = 100,000 - 7,064.775; taxable before QBI = AGI - 16,100 = 76,835.225. The business income deduction is capped at 20% of that
        // (15,367.045), leaving 61,468.18: 1,240 + 4,560 + 22% x 11,068.18.
        e.QbiDeduction.Should().Be(15_367.05m);
        e.IncomeTax.Should().Be(8_235m);
    }

    [Fact]
    public void Self_employment_social_security_stops_at_the_shared_wage_base()
    {
        // Wages already exceed the 2026 base (184,500) so only Medicare applies to SE earnings.
        var e = TaxEngine.Estimate(In(wages: 200_000m, se: 10_000m), Nov30);

        e.SelfEmploymentTax.Should().Be(267.82m); // 9,235 * 2.9%
    }

    [Fact]
    public void Self_employment_under_the_minimum_owes_no_se_tax()
    {
        TaxEngine.Estimate(In(se: 400m), Nov30).SelfEmploymentTax.Should().Be(0m);
    }

    [Fact]
    public void Child_credit_reduces_income_tax_and_cannot_go_below_zero()
    {
        var e = TaxEngine.Estimate(In(FilingStatus.MarriedFilingJointly, wages: 200_000m, kids: 2), Nov30);

        e.ChildTaxCredit.Should().Be(4_400m);
        e.IncomeTax.Should().Be(21_940m); // 26,340 before credit

        var poor = TaxEngine.Estimate(In(FilingStatus.MarriedFilingJointly, wages: 40_000m, kids: 3), Nov30);
        poor.IncomeTax.Should().Be(0m);
    }

    [Fact]
    public void Child_credit_phases_out_above_the_threshold()
    {
        // Single, AGI 210,000: $10,000 over -> 10 x $50 = $500 less.
        var e = TaxEngine.Estimate(In(wages: 210_000m, kids: 1), Nov30);

        e.ChildTaxCredit.Should().Be(1_700m);
    }

    [Fact]
    public void Long_term_gains_in_the_zero_bracket_are_untaxed()
    {
        var e = TaxEngine.Estimate(In(wages: 30_000m, gains: 10_000m), Nov30);

        e.TaxableIncome.Should().Be(23_900m);
        e.IncomeTax.Should().Be(1_420m); // ordinary 13,900 only
    }

    [Fact]
    public void Long_term_gains_stack_into_the_fifteen_percent_band()
    {
        // ordinary taxable 39,900 (wages 56,000 - 16,100); gains 20,000: 9,550 at 0% (to 49,450), 10,450 at 15%.
        var e = TaxEngine.Estimate(In(wages: 56_000m, gains: 20_000m), Nov30);

        // Wages and gains are both in AGI: taxable = 76,000 - 16,100 = 59,900; ordinary = 39,900.
        e.IncomeTax.Should().Be(TaxEngine.BracketTax(TaxYearParameters.For(2026)!.Status[FilingStatus.Single].Brackets, 39_900m) + 1_567.5m);
    }

    [Fact]
    public void Itemizing_only_when_it_beats_the_standard_deduction()
    {
        TaxEngine.Estimate(In(wages: 100_000m, itemized: 10_000m), Nov30).Itemizing.Should().BeFalse();

        var e = TaxEngine.Estimate(In(wages: 100_000m, itemized: 30_000m), Nov30);
        e.Itemizing.Should().BeTrue();
        e.Deduction.Should().Be(30_000m);
    }

    [Fact]
    public void Additional_medicare_and_niit_apply_above_their_thresholds()
    {
        var e = TaxEngine.Estimate(In(wages: 250_000m, other: 20_000m), Nov30);

        e.AdditionalMedicareTax.Should().Be(450m);       // 0.9% of 50,000
        e.NetInvestmentIncomeTax.Should().Be(760m);      // 3.8% of min(20,000, 270,000-200,000)
    }

    [Fact]
    public void Remaining_balance_and_safe_harbor_use_what_was_already_paid()
    {
        var e = TaxEngine.Estimate(In(wages: 100_000m, paid: 5_000m), Nov30);

        e.FederalLiability.Should().Be(13_170m);
        e.FederalRemaining.Should().Be(8_170m);
        e.SafeHarborRequired.Should().Be(11_853m); // 90%
        e.EstimatedPaymentRemaining.Should().Be(6_853m);
        e.Quarterly.Count(q => !q.Past).Should().Be(1); // only Jan 15 is still ahead on Nov 30
        e.Quarterly.Single(q => !q.Past).Amount.Should().Be(6_853m);
    }

    [Fact]
    public void Prior_year_safe_harbor_wins_when_lower_and_high_income_uses_110_percent()
    {
        var low = TaxEngine.Estimate(In(wages: 100_000m, prior: 8_000m), new DateOnly(2026, 1, 2));
        low.SafeHarborRequired.Should().Be(8_000m);

        var high = TaxEngine.Estimate(In(wages: 400_000m, prior: 50_000m), new DateOnly(2026, 1, 2));
        high.SafeHarborRequired.Should().Be(55_000m);
        high.Quarterly.Should().HaveCount(4).And.OnlyContain(q => !q.Past);
    }

    [Fact]
    public void Overpaid_shows_a_negative_remaining_and_no_estimated_payments()
    {
        var e = TaxEngine.Estimate(In(wages: 100_000m, paid: 20_000m), Nov30);

        e.FederalRemaining.Should().Be(-6_830m);
        e.EstimatedPaymentRemaining.Should().Be(0m);
        e.Quarterly.Should().OnlyContain(q => q.Amount == 0m);
    }

    [Fact]
    public void Zero_income_is_all_zero_without_dividing_by_zero()
    {
        var e = TaxEngine.Estimate(In(), Nov30);

        e.TotalTax.Should().Be(0m);
        e.EffectiveRate.Should().Be(0m);
        e.MarginalRate.Should().Be(0.10m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Every_year_and_status_has_ascending_brackets_starting_at_zero(int statusIndex)
    {
        var status = (FilingStatus)statusIndex;
        foreach (var year in TaxYearParameters.SupportedYears)
        {
            var b = TaxYearParameters.For(year)!.Status[status].Brackets;
            b[0].Floor.Should().Be(0m);
            b.Select(x => x.Floor).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            b.Should().HaveCount(7);
        }
    }

    [Fact]
    public void Unsupported_year_throws()
    {
        var act = () => TaxEngine.Estimate(In(year: 2024, wages: 1m), Nov30);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(2026, 6, 30, 50_000, 100_000)]   // roughly half a year -> about double
    [InlineData(2026, 1, 10, 5_000, 5_000)]      // under 30 days: no extrapolation
    [InlineData(2026, 12, 31, 80_000, 80_000)]   // complete year used as is
    public void Projection_annualises_the_year_to_date(int y, int m, int d, int toDate, int expectedApprox)
    {
        var to = new DateOnly(y, m, d);
        var projected = TaxService.Project(toDate, new DateOnly(y, 1, 1), to, new DateOnly(y, 12, 31));

        projected.Should().BeApproximately(expectedApprox, expectedApprox * 0.02m);
    }
}
