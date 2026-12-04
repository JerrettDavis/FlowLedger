using FlowLedger.Application.Features.Billing;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

public sealed class BillingOptionsValidatorTests
{
    [Fact]
    public void Absent_configuration_is_Disabled_and_valid()
    {
        BillingOptionsValidator.Validate(new BillingOptions()).Should().BeEmpty();
    }

    [Fact]
    public void Disabled_billing_ignores_whatever_else_is_configured()
    {
        var options = Enabled();
        options.Mode = BillingMode.Disabled;
        options.BasePlan.MonthlyPrice = -1m;
        options.Trains.Clear();

        BillingOptionsValidator.Validate(options).Should().BeEmpty();
    }

    [Fact]
    public void A_complete_Enabled_configuration_is_valid_in_both_accrual_modes()
    {
        BillingOptionsValidator.Validate(Enabled(LicenceAccrualMode.Monthly)).Should().BeEmpty();
        BillingOptionsValidator.Validate(Enabled(LicenceAccrualMode.ContinuousYear)).Should().BeEmpty();
    }

    [Fact]
    public void Enabled_with_nothing_configured_reports_what_is_missing()
    {
        var errors = BillingOptionsValidator.Validate(new BillingOptions { Mode = BillingMode.Enabled });

        errors.Should().Contain(e => e.Contains("Billing:Trains"))
            .And.Contain(e => e.Contains("Billing:AppReleaseTrain"))
            .And.Contain(e => e.Contains("Billing:BasePlan:Name"))
            .And.Contain(e => e.Contains("MonthsPerTrain"));
    }

    [Fact]
    public void The_app_train_must_be_on_the_release_calendar()
    {
        var o = Enabled();
        o.AppReleaseTrain = "2030.1";
        BillingOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("not in Billing:Trains");
    }

    [Theory]
    [InlineData("2026")]
    [InlineData("v2026.1")]
    [InlineData("2026.0")]
    [InlineData("1999.1")]
    [InlineData("2026.1.2")]
    [InlineData("")]
    public void Malformed_trains_are_rejected(string train)
    {
        var o = Enabled();
        o.Trains[0].Train = train;
        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("Billing:Trains:0:Train"));
    }

    [Fact]
    public void A_train_cannot_be_listed_twice()
    {
        var o = Enabled();
        o.Trains.Add(new TrainReleaseOptions { Train = "2025.1", ReleasedOn = D(2025, 2, 1) });
        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("twice"));
    }

    [Fact]
    public void A_newer_train_cannot_be_released_before_an_older_one()
    {
        var o = Enabled();
        o.Trains[2].ReleasedOn = D(2025, 6, 1);   // 2026.1 before 2025.2 (Oct 2025)
        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("released before"));
    }

    [Fact]
    public void Prices_and_costs_must_not_be_negative()
    {
        var o = Enabled();
        o.BasePlan.MonthlyPrice = -5m;
        o.Connectivity.MonthlyMinimum = -1m;
        o.AddOns[1].MonthlyPrice = -25m;
        o.ProviderCostPlans[0].MonthlyBase = -100m;
        o.ProviderCostPlans[0].PerAdditionalUser = -2m;
        o.ProviderCostPlans[0].IncludedActiveUsers = -1;

        BillingOptionsValidator.Validate(o).Should().HaveCount(6);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void Capacity_alert_percent_must_be_between_0_and_100(int percent)
    {
        var o = Enabled();
        o.ProviderCostPlans[0].CapacityAlertPercent = percent;

        BillingOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("CapacityAlertPercent");
    }

    [Fact]
    public void Add_on_ids_are_required_and_unique_ignoring_case()
    {
        var o = Enabled();
        o.AddOns[0].Id = " ";
        o.AddOns[2].Id = "PRO";

        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("AddOns:0:Id")).And.Contain(e => e.Contains("twice"));
    }

    [Fact]
    public void Cost_plans_need_unique_names()
    {
        var o = Enabled();
        o.ProviderCostPlans.Add(new ProviderCostPlanOptions { Name = "quiltt" });
        o.ProviderCostPlans.Add(new ProviderCostPlanOptions { Name = null });

        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("twice")).And.Contain(e => e.Contains("ProviderCostPlans:2:Name"));
    }

    [Fact]
    public void The_accrual_mode_must_be_a_known_value_and_months_per_train_positive()
    {
        var o = Enabled();
        o.Licence.AccrualMode = (LicenceAccrualMode)99;
        o.Licence.MonthsPerTrain = 0;

        BillingOptionsValidator.Validate(o).Should().Contain(e => e.Contains("AccrualMode")).And.Contain(e => e.Contains("MonthsPerTrain"));
    }

    // ── value types ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026.1", 2026, 1)]
    [InlineData("2099.12", 2099, 12)]
    public void Release_trains_parse_and_round_trip(string text, int year, int sequence)
    {
        var train = ReleaseTrain.Parse(text);
        train.Should().Be(new ReleaseTrain(year, sequence));
        train.ToString().Should().Be(text);
    }

    [Fact]
    public void Release_trains_order_by_year_then_sequence()
    {
        (T2025_2 < T2026_1).Should().BeTrue();
        (T2026_2 > T2026_1).Should().BeTrue();
        (ReleaseTrain.Parse("2026.1") >= T2026_1).Should().BeTrue();
        new[] { T2026_2, T2025_1, T2027_1, T2026_1 }.Order().Should().Equal(T2025_1, T2026_1, T2026_2, T2027_1);
        FluentActions.Invoking(() => ReleaseTrain.Parse("nope")).Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("tax.estimator", true)]
    [InlineData("a", true)]
    [InlineData("a.b2.c", true)]
    [InlineData("", false)]
    [InlineData("Tax.estimator", false)]
    [InlineData("tax.", false)]
    [InlineData(".tax", false)]
    [InlineData("tax..x", false)]
    [InlineData("tax.1x", false)]
    [InlineData("tax estimator", false)]
    public void Feature_keys_are_lower_case_dotted_segments(string text, bool valid)
    {
        FeatureKey.TryFrom(text, out var key).Should().Be(valid);
        if (valid)
        {
            key.Value.Should().Be(text);
        }
        else
        {
            FluentActions.Invoking(() => FeatureKey.From(text)).Should().Throw<ArgumentException>();
        }
    }
}
