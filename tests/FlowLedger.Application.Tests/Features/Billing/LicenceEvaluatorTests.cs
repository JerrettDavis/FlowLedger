using FlowLedger.Application.Features.Billing;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>The fallback-version rule (ADR 0024), named after the ADR's own sentences. Schedule: see <see cref="BillingTestData.Schedule"/>.</summary>
public sealed class LicenceEvaluatorTests
{
    private static ReleaseTrain? Covered(LicenceRecord l, DateTimeOffset now, LicenceAccrualMode mode = LicenceAccrualMode.Monthly) =>
        LicenceEvaluator.CoveredTrain(l, Schedule(), mode, 12, now);

    // ── active window ────────────────────────────────────────────────────────

    [Fact]
    public void A_licence_is_active_from_the_period_start_inclusive()
    {
        var l = Licence([P(D(2025, 1, 1), D(2025, 2, 1))]);
        LicenceEvaluator.IsActive(l, D(2025, 1, 1)).Should().BeTrue();
        LicenceEvaluator.IsActive(l, D(2024, 12, 31)).Should().BeFalse();
    }

    [Fact]
    public void A_licence_is_no_longer_active_at_the_period_end_instant()
    {
        var l = Licence([P(D(2025, 1, 1), D(2025, 2, 1))]);
        LicenceEvaluator.IsActive(l, D(2025, 2, 1).AddTicks(-1)).Should().BeTrue();
        LicenceEvaluator.IsActive(l, D(2025, 2, 1)).Should().BeFalse();
    }

    [Fact]
    public void An_empty_or_inverted_period_never_makes_a_licence_active()
    {
        var l = Licence([P(D(2025, 1, 1), D(2025, 1, 1)), P(D(2025, 3, 1), D(2025, 2, 1))]);
        LicenceEvaluator.IsActive(l, D(2025, 1, 1)).Should().BeFalse();
        LicenceEvaluator.IsActive(l, D(2025, 2, 15)).Should().BeFalse();
        Covered(l, D(2026, 1, 1)).Should().BeNull();
    }

    // ── a lapsed licence keeps the highest covered train ─────────────────────

    [Fact]
    public void Twelve_paid_months_cover_one_train_past_the_train_in_effect_when_paying_began()
    {
        // began on 2025.1; one year earns one train; 2025.2 shipped during the paid year
        Covered(Licence([P(D(2025, 1, 1), D(2026, 1, 1))]), D(2026, 3, 1)).Should().Be(T2025_2);
    }

    [Fact]
    public void A_train_released_on_the_lapse_instant_was_not_paid_for()
    {
        // 2026.1 ships exactly when the year ends: the licence stays on 2025.2
        Covered(Licence([P(D(2025, 1, 1), D(2026, 1, 1))]), D(2026, 3, 1)).Should().Be(T2025_2);
        // one tick later 2026.1 shipped inside paid time, but a single earned credit still only reaches 2025.2
        Covered(Licence([P(D(2025, 1, 1), D(2026, 1, 1).AddTicks(1))]), D(2026, 3, 1)).Should().Be(T2025_2);
    }

    [Fact]
    public void Under_twelve_paid_months_keep_only_the_train_in_effect_when_paying_began()
    {
        Covered(Licence([P(D(2025, 1, 1), D(2025, 12, 1))]), D(2026, 3, 1)).Should().Be(T2025_1);
    }

    [Fact]
    public void Two_paid_years_cover_two_trains_past_the_baseline_capped_by_what_shipped_while_paid()
    {
        // 2025.1 baseline + 2 credits = 2026.1; 2026.2 shipped during year two but was not earned yet
        Covered(Licence([P(D(2025, 1, 1), D(2027, 1, 1))]), D(2027, 6, 1)).Should().Be(T2026_1);
    }

    [Fact]
    public void Paid_time_that_began_before_any_train_shipped_covers_nothing_until_a_year_is_earned()
    {
        Covered(Licence([P(D(2024, 6, 1), D(2024, 12, 1))]), D(2026, 1, 1)).Should().BeNull();
        // a full year from 2024-06-01 earns one credit, but only 2025.1 (Jan 2025) shipped inside the paid year
        Covered(Licence([P(D(2024, 6, 1), D(2025, 6, 1))]), D(2026, 1, 1)).Should().Be(T2025_1);
    }

    [Fact]
    public void No_paid_history_covers_no_train()
    {
        Covered(Licence([]), D(2026, 1, 1)).Should().BeNull();
    }

    [Fact]
    public void A_period_that_has_not_started_accrues_nothing()
    {
        Covered(Licence([P(D(2026, 6, 1), D(2027, 6, 1))]), D(2026, 1, 1)).Should().BeNull();
    }

    [Fact]
    public void A_period_still_running_is_counted_only_up_to_now()
    {
        // a year booked in advance, but only 6 months elapsed: no credit yet
        Covered(Licence([P(D(2025, 1, 1), D(2026, 1, 1))]), D(2025, 7, 1)).Should().Be(T2025_1);
    }

    // ── accrual modes ────────────────────────────────────────────────────────

    private static LicenceRecord TwoSixMonthRunsWithAGap() =>
        Licence([P(D(2025, 1, 1), D(2025, 7, 1)), P(D(2025, 8, 1), D(2026, 2, 1))]);

    [Fact]
    public void Monthly_accrual_adds_paid_months_across_a_gap()
    {
        Covered(TwoSixMonthRunsWithAGap(), D(2026, 6, 1), LicenceAccrualMode.Monthly).Should().Be(T2025_2);
    }

    [Fact]
    public void ContinuousYear_accrual_never_combines_runs_separated_by_a_gap()
    {
        // two 6-month runs, neither reaches a year; the best baseline is the train in effect when the later run began (still 2025.1)
        Covered(TwoSixMonthRunsWithAGap(), D(2026, 6, 1), LicenceAccrualMode.ContinuousYear).Should().Be(T2025_1);
    }

    [Fact]
    public void ContinuousYear_scores_each_run_on_its_own_and_keeps_the_best()
    {
        var l = Licence([P(D(2025, 1, 1), D(2025, 3, 1)), P(D(2025, 10, 15), D(2026, 10, 15))]);
        // run 2: baseline 2025.2 (Oct 1), a full year earns one credit -> 2026.1; run 1 is only two months
        Covered(l, D(2027, 2, 1), LicenceAccrualMode.ContinuousYear).Should().Be(T2026_1);
    }

    [Fact]
    public void Monthly_renewals_that_touch_are_one_continuous_run()
    {
        var months = Enumerable.Range(1, 12).Select(m => P(D(2025, m, 1), m == 12 ? D(2026, 1, 1) : D(2025, m + 1, 1))).ToList();
        Covered(Licence(months), D(2026, 3, 1), LicenceAccrualMode.ContinuousYear).Should().Be(T2025_2);
    }

    [Fact]
    public void Overlapping_periods_are_not_counted_twice()
    {
        // 8 merged months, not 8 + 6: no credit
        var l = Licence([P(D(2025, 1, 1), D(2025, 9, 1)), P(D(2025, 3, 1), D(2025, 9, 1))]);
        Covered(l, D(2026, 3, 1), LicenceAccrualMode.Monthly).Should().Be(T2025_1);
    }

    [Fact]
    public void Periods_may_be_supplied_in_any_order()
    {
        var a = Licence([P(D(2025, 1, 1), D(2025, 7, 1)), P(D(2025, 8, 1), D(2026, 2, 1))]);
        var b = Licence([P(D(2025, 8, 1), D(2026, 2, 1)), P(D(2025, 1, 1), D(2025, 7, 1))]);
        Covered(b, D(2026, 6, 1)).Should().Be(Covered(a, D(2026, 6, 1)));
    }

    [Fact]
    public void A_configured_months_per_train_scales_the_accrual()
    {
        var l = Licence([P(D(2025, 1, 1), D(2025, 7, 1))]);
        LicenceEvaluator.CoveredTrain(l, Schedule(), LicenceAccrualMode.Monthly, 6, D(2026, 1, 1)).Should().Be(T2025_1);   // credit 1 but cap: only 2025.1 shipped by July
        LicenceEvaluator.CoveredTrain(l, Schedule(), LicenceAccrualMode.Monthly, 0, D(2026, 1, 1)).Should().BeNull();      // invalid config fails closed
    }

    // ── month arithmetic ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(2025, 1, 31, 2025, 2, 28, 1)]   // Jan 31 + 1 month clamps to Feb 28
    [InlineData(2025, 1, 31, 2025, 2, 27, 0)]
    [InlineData(2025, 1, 31, 2025, 3, 31, 2)]
    [InlineData(2024, 1, 31, 2024, 2, 29, 1)]   // leap year
    [InlineData(2025, 1, 31, 2026, 1, 31, 12)]
    [InlineData(2025, 1, 1, 2025, 1, 1, 0)]
    [InlineData(2025, 3, 1, 2025, 1, 1, 0)]     // inverted
    public void Whole_months_follow_calendar_months_with_month_end_clamping(int sy, int sm, int sd, int ey, int em, int ed, int expected)
    {
        LicenceEvaluator.WholeMonths(D(sy, sm, sd), D(ey, em, ed)).Should().Be(expected);
    }
}
