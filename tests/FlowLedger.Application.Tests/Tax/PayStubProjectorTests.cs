using FlowLedger.Application.Features.Tax;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Tax;

/// <summary>Pay stub projection to year end. Synthetic figures, hand-computed.</summary>
public class PayStubProjectorTests
{
    private static PayStubProjectionRequest Stub(DateOnly payDate, PayFrequency frequency = PayFrequency.Weekly) => new(
        payDate, frequency,
        GrossYtd: 100_000m, FederalTaxableWagesYtd: 92_000m, RetirementYtd: 1_000m, HealthAndOtherPreTaxYtd: 7_000m,
        FederalWithholdingYtd: 10_000m, StateWithholdingYtd: 4_000m,
        GrossPerPeriod: 2_000m, RetirementPerPeriod: 100m, HealthAndOtherPreTaxPerPeriod: 150m,
        FederalWithholdingPerPeriod: 120m, StateWithholdingPerPeriod: 70m);

    [Theory]
    [InlineData("2026-12-02", "Weekly", 4)]      // 12/9, 12/16, 12/23, 12/30
    [InlineData("2026-12-30", "Weekly", 0)]
    [InlineData("2026-12-02", "BiWeekly", 2)]    // 12/16, 12/30
    [InlineData("2026-11-20", "SemiMonthly", 3)] // 11/30, 12/15, 12/31
    [InlineData("2026-12-31", "SemiMonthly", 0)]
    [InlineData("2026-10-31", "Monthly", 2)]     // 11/30, 12/31
    public void Counts_the_paychecks_left_in_the_year(string payDate, string frequency, int expected) =>
        PayStubProjector.PaychecksAfter(DateOnly.Parse(payDate), Enum.Parse<PayFrequency>(frequency)).Should().Be(expected);

    [Fact]
    public void Projects_year_to_date_plus_the_remaining_paychecks()
    {
        var p = PayStubProjector.Project(Stub(new DateOnly(2026, 12, 2)));

        p.PaychecksRemaining.Should().Be(4);
        p.ProjectedGross.Should().Be(108_000m);
        p.ProjectedRetirement.Should().Be(1_400m);
        p.ProjectedHealthAndOtherPreTax.Should().Be(7_600m);
        p.ProjectedFederalWithholding.Should().Be(10_480m);
        p.ProjectedStateWithholding.Should().Be(4_280m);
        // Box 1 grows by gross less pre-tax deductions each check: 92,000 + 4 x (2,000 - 100 - 150).
        p.ProjectedFederalTaxableWages.Should().Be(99_000m);
    }

    [Fact]
    public void Suggested_wages_less_deductions_equal_box_1_so_imputed_income_is_kept()
    {
        var p = PayStubProjector.Project(Stub(new DateOnly(2026, 12, 2)));

        p.Suggested.ExpectedPreTaxRetirement.Should().Be(9_000m);
        p.Suggested.ExpectedWages.Should().Be(108_000m);
        (p.Suggested.ExpectedWages - p.Suggested.ExpectedPreTaxRetirement).Should().Be(p.ProjectedFederalTaxableWages);
        p.Suggested.ExpectedFederalWithholding.Should().Be(10_480m);
    }

    [Fact]
    public void Bonuses_and_other_household_income_are_added_in_full()
    {
        var r = Stub(new DateOnly(2026, 12, 2)) with
        {
            ExtraGrossExpected = 5_000m,
            OtherHouseholdWages = 60_000m,
            OtherHouseholdPreTax = 3_000m,
            OtherHouseholdFederalWithholding = 6_000m,
        };

        var p = PayStubProjector.Project(r);

        p.ProjectedGross.Should().Be(113_000m);
        p.Suggested.ExpectedWages.Should().Be(173_000m);
        p.Suggested.ExpectedPreTaxRetirement.Should().Be(12_000m);
        p.Suggested.ExpectedFederalWithholding.Should().Be(16_480m);
        p.Notes.Should().NotContain(n => n.Contains("No other household income"));
    }

    [Fact]
    public void Warns_when_no_other_household_income_is_included() =>
        PayStubProjector.Project(Stub(new DateOnly(2026, 12, 2))).Notes.Should().Contain(n => n.Contains("No other household income"));

    [Fact]
    public void Validate_rejects_negative_amounts_and_unknown_frequency()
    {
        Stub(new DateOnly(2026, 12, 2)).Validate().Should().BeNull();
        (Stub(new DateOnly(2026, 12, 2)) with { GrossYtd = -1m }).Validate()!.Value.Field.Should().Be("grossYtd");
        (Stub(new DateOnly(2026, 12, 2)) with { Frequency = (PayFrequency)99 }).Validate()!.Value.Field.Should().Be("frequency");
    }
}
