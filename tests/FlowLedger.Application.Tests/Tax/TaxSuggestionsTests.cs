using FlowLedger.Application.Features.Tax;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

/// <summary>Planning suggestions built on the estimate. Synthetic figures only.</summary>
public class TaxSuggestionsTests
{
    private static readonly DateOnly Dec2 = new(2026, 12, 2);

    private static TaxInputs In(
        decimal wages = 150_000m, decimal retirement = 0m, decimal se = 0m, decimal paid = 0m, decimal? prior = null, decimal care = 0m,
        ItemizedCandidates? candidates = null, FilingStatus status = FilingStatus.MarriedFilingJointly, decimal statePct = 4.5m) =>
        new(2026, status, wages, retirement, se, 0, 0, 0, 1, statePct, paid, prior, 0, candidates, care, null);

    private static IReadOnlyList<TaxSuggestion> For(TaxInputs i, DateOnly? today = null)
    {
        var d = today ?? Dec2;
        return TaxSuggestions.Build(i, TaxEngine.Estimate(i, d), d);
    }

    [Fact]
    public void Past_and_future_years_get_no_suggestions()
    {
        var i = In();
        TaxSuggestions.Build(i, TaxEngine.Estimate(i, Dec2), new DateOnly(2027, 1, 5)).Should().BeEmpty();
        TaxSuggestions.Build(i, TaxEngine.Estimate(i, Dec2), new DateOnly(2025, 6, 1)).Should().BeEmpty();
    }

    [Fact]
    public void Owing_with_a_safe_harbor_shortfall_leads_with_an_estimated_payment_for_the_next_due_date()
    {
        var s = For(In(paid: 5_000m, prior: 20_000m));

        s[0].Kind.Should().Be("Payment");
        s[0].By.Should().Be(new DateOnly(2027, 1, 15));
        s[0].Amount.Should().BePositive();
        s[0].Title.Should().Contain("estimated payment").And.Contain("Jan 15");
    }

    [Fact]
    public void Meeting_the_safe_harbor_but_still_owing_says_to_set_the_money_aside()
    {
        // Prior-year tax of 1,000 makes the safe harbor tiny, and 9,999 withheld clears it, yet federal tax is still higher.
        var s = For(In(paid: 9_999m, prior: 1_000m));

        s.Should().Contain(x => x.Kind == "Payment" && x.Title.StartsWith("Set aside"));
    }

    [Fact]
    public void Owing_suggests_extra_weekly_withholding_over_the_weeks_left()
    {
        var s = For(In(paid: 5_000m, prior: 1_000m), new DateOnly(2026, 10, 1));

        var w = s.Single(x => x.Kind == "Withholding");
        w.Title.Should().Contain("Raise paycheck withholding");
        w.Amount.Should().BePositive();
    }

    [Fact]
    public void A_big_refund_suggests_lowering_withholding()
    {
        var s = For(In(paid: 60_000m), new DateOnly(2026, 10, 1));

        s.Should().Contain(x => x.Kind == "Withholding" && x.Title.Contains("refund"));
    }

    [Fact]
    public void No_withholding_idea_in_the_last_eight_weeks_of_the_year() =>
        For(In(paid: 5_000m, prior: 1_000m)).Should().NotContain(x => x.Kind == "Withholding");

    [Fact]
    public void Retirement_idea_has_savings_that_match_a_rerun_of_the_estimate()
    {
        var i = In(retirement: 4_000m);
        var s = For(i).Single(x => x.Kind == "Retirement");

        s.Amount.Should().Be(5_000m);
        var before = TaxEngine.Estimate(i, Dec2);
        var after = TaxEngine.Estimate(i with { PreTaxRetirement = 9_000m }, Dec2);
        var expected = Math.Round((before.FederalLiability + before.StateTax) - (after.FederalLiability + after.StateTax), 0);
        s.EstimatedSavings.Should().Be(expected);
        s.EstimatedSavings.Should().BeGreaterThan(1_000m);
    }

    [Fact]
    public void No_retirement_idea_when_the_limit_is_reached_or_the_bracket_is_low()
    {
        For(In(retirement: 24_500m)).Should().NotContain(x => x.Kind == "Retirement");
        For(In(wages: 40_000m)).Should().NotContain(x => x.Kind == "Retirement");
    }

    [Fact]
    public void Self_employment_profit_gets_sep_and_business_purchase_ideas()
    {
        var s = For(In(se: 20_000m));

        var sep = s.Single(x => x.Kind == "SelfEmployedRetirement");
        sep.Amount.Should().BeGreaterThan(3_000m).And.BeLessThan(4_000m); // 20% of (20,000 - half of SE tax)
        sep.EstimatedSavings.Should().BePositive();
        s.Single(x => x.Kind == "BusinessPurchase").EstimatedSavings.Should().BeGreaterThan(200m); // 22% bracket + 4.5% state + Medicare on 92.35%
    }

    [Fact]
    public void No_business_ideas_without_self_employment_profit() =>
        For(In()).Should().NotContain(x => x.Kind == "SelfEmployedRetirement" || x.Kind == "BusinessPurchase");

    [Fact]
    public void Dependent_care_fsa_idea_nets_out_the_care_credit_it_replaces()
    {
        var i = In(care: 6_000m);
        var e = TaxEngine.Estimate(i, Dec2);
        var s = For(i).Single(x => x.Kind == "DependentCare");

        s.Amount.Should().Be(6_000m);
        s.EstimatedSavings.Should().Be(Math.Round(6_000m * (e.MarginalRate + 0.045m + 0.0765m) - e.DependentCareCredit, 0));
    }

    [Fact]
    public void Bunching_is_suggested_only_when_close_to_itemizing()
    {
        var close = new ItemizedCandidates(MortgageInterest: 12_000m, StateLocalTaxes: 8_000m, Charity: 2_000m, Medical: 0m);
        For(In(candidates: close)).Should().Contain(x => x.Kind == "Charity");
        For(In(candidates: new ItemizedCandidates(1_000m, 500m, 100m, 0m))).Should().NotContain(x => x.Kind == "Charity");
    }

    [Fact]
    public void Ideas_with_negligible_savings_are_left_out_and_payment_sorts_first()
    {
        var s = For(In(se: 20_000m, paid: 5_000m, prior: 20_000m));

        s[0].Kind.Should().Be("Payment");
        s.Skip(1).Select(x => x.EstimatedSavings ?? 0m).Should().BeInDescendingOrder();
    }
}
