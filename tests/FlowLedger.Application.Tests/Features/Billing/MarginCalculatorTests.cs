using FlowLedger.Application.Features.Billing;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

public sealed class MarginCalculatorTests
{
    [Theory]
    [InlineData(0, 100)]     // the base is owed with nobody on it
    [InlineData(1, 100)]
    [InlineData(50, 100)]    // exactly the included users
    [InlineData(51, 102)]    // first additional user
    [InlineData(60, 120)]
    [InlineData(150, 300)]
    public void The_Quiltt_plan_bills_100_for_50_users_then_2_per_additional(int users, decimal expected)
    {
        MarginCalculator.ProviderCost(Quiltt(), users).Should().Be(expected);
    }

    [Fact]
    public void Zero_users_is_a_pure_loss_with_no_ratio()
    {
        var report = MarginCalculator.Calculate(Enabled(), Quiltt(), 0);

        report.Should().Be(new MarginReport(0, 0m, 100m, -100m, null));
    }

    [Fact]
    public void Fifty_users_pay_base_plus_a_separate_connectivity_line()
    {
        var report = MarginCalculator.Calculate(Enabled(connectivityIncluded: false), Quiltt(), 50);

        report.Revenue.Should().Be(500m);   // 50 x (5 + 5)
        report.ProviderCost.Should().Be(100m);
        report.Margin.Should().Be(400m);
        report.MarginRatio.Should().Be(0.8m);
    }

    [Fact]
    public void With_connectivity_included_revenue_is_the_base_plan_alone()
    {
        var report = MarginCalculator.Calculate(Enabled(connectivityIncluded: true), Quiltt(), 50);

        report.Revenue.Should().Be(250m);
        report.Margin.Should().Be(150m);
        report.MarginRatio.Should().Be(0.6m);
    }

    [Fact]
    public void The_fifty_first_user_costs_more_than_it_may_earn_when_connectivity_is_included()
    {
        var at50 = MarginCalculator.Calculate(Enabled(connectivityIncluded: true), Quiltt(), 50);
        var at51 = MarginCalculator.Calculate(Enabled(connectivityIncluded: true), Quiltt(), 51);

        (at51.Margin - at50.Margin).Should().Be(3m);   // +5 revenue, +2 cost
    }

    [Fact]
    public void Add_on_subscribers_add_their_tier_price_and_unknown_add_ons_are_ignored()
    {
        var subscribers = new Dictionary<string, int> { ["plus"] = 2, ["pro"] = 1, ["gone"] = 9 };
        var report = MarginCalculator.Calculate(Enabled(), Quiltt(), 10, subscribers);

        report.Revenue.Should().Be(100m + (2 * 10m) + 25m);
        report.Margin.Should().Be(145m - 100m);
    }

    [Fact]
    public void Money_stays_exact_decimal()
    {
        var o = Enabled();
        o.BasePlan.MonthlyPrice = 4.99m;
        o.Connectivity.MonthlyMinimum = 0.10m;
        MarginCalculator.Calculate(o, Quiltt(), 3).Revenue.Should().Be(15.27m);
    }

    [Fact]
    public void Negative_counts_are_rejected()
    {
        FluentActions.Invoking(() => MarginCalculator.Calculate(Enabled(), Quiltt(), -1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => MarginCalculator.ProviderCost(Quiltt(), -1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => MarginCalculator.Calculate(Enabled(), Quiltt(), 1, new Dictionary<string, int> { ["plus"] = -1 }))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("addOnSubscribers");
    }
}
