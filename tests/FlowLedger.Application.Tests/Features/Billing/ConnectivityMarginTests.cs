using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>ADR 0024 B3: the operator margin report. Numbers come from configuration and stored data; the arithmetic is MarginCalculator.</summary>
public sealed class ConnectivityMarginTests
{
    private sealed class FakeData : IMarginDataSource
    {
        public List<ProviderMonthUsage> Usage { get; } = [];

        public List<PaidTenantPeriod> Paid { get; } = [];

        public Task<IReadOnlyList<ProviderMonthUsage>> ReadUsageAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderMonthUsage>>([.. Usage.Where(u => u.Month >= from && u.Month <= to)]);

        public Task<IReadOnlyDictionary<DateOnly, int>> ReadActiveTenantsAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<DateOnly, int>>(Usage.Where(u => u.Month >= from && u.Month <= to)
                .GroupBy(u => u.Month).ToDictionary(g => g.Key, g => g.Max(u => u.ActiveTenants)));

        public Task<IReadOnlyList<PaidTenantPeriod>> ReadPaidPeriodsAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PaidTenantPeriod>>(Paid);
    }

    private static readonly DateOnly March = new(2026, 3, 1);

    private static ConnectivityMarginService Service(FakeData data, BillingOptions? options = null) =>
        new(options ?? Enabled(), data, TestClock.At(D(2026, 3, 20)));

    private static void Pay(FakeData data, int tenants, string[]? addOns = null)
    {
        for (var i = 0; i < tenants; i++)
        {
            data.Paid.Add(new PaidTenantPeriod(Guid.NewGuid(), D(2026, 1, 1), D(2026, 12, 1), addOns ?? []));
        }
    }

    // ── MAU boundary with the Quiltt plan ($100 for 50 users, $2 each beyond) ──

    [Theory]
    [InlineData(39, 100, "ok")]
    [InlineData(40, 100, "near")]
    [InlineData(49, 100, "near")]
    [InlineData(50, 100, "near")]
    [InlineData(51, 102, "over")]
    public async Task Provider_cost_at_the_included_user_boundary(int users, decimal expectedCost, string expectedStatus)
    {
        var data = new FakeData();
        data.Usage.Add(new ProviderMonthUsage(March, "quiltt", users));
        Pay(data, users);

        var month = (await Service(data).BuildAsync(March, March, default)).Months.Single();

        month.ProviderCost.Should().Be(expectedCost);
        month.Providers.Single().Should().BeEquivalentTo(
            new ProviderMarginLine("quiltt", users, true, "Quiltt", expectedCost, 10) { IncludedActiveUsers = 50, CapacityStatus = expectedStatus });
        month.ActiveUsers.Should().Be(users);
        month.PayingTenants.Should().Be(users);
    }

    [Theory]
    [InlineData(0, 45, "ok")]       // alert switched off
    [InlineData(100, 49, "ok")]     // only past the included users
    [InlineData(100, 50, "near")]
    [InlineData(100, 51, "over")]
    public void Capacity_threshold_is_configurable(int percent, int users, string expected)
    {
        var plan = Quiltt();
        plan.CapacityAlertPercent = percent;

        ProviderCapacity.Assess(plan, users).Should().Be(expected);
    }

    [Fact]
    public void A_plan_with_no_included_users_never_flags_capacity()
    {
        var plan = Quiltt();
        plan.IncludedActiveUsers = 0;

        ProviderCapacity.Assess(plan, 500).Should().Be(ProviderCapacity.Ok);
    }

    [Fact]
    public async Task Revenue_margin_and_ratio_follow_the_configured_prices()
    {
        var data = new FakeData();
        data.Usage.Add(new ProviderMonthUsage(March, "quiltt", 51));
        Pay(data, 51);

        var month = (await Service(data).BuildAsync(March, March, default)).Months.Single();

        month.Revenue.Should().Be(51 * (5m + 5m));               // base 5 + connectivity 5 per user
        month.ProviderCost.Should().Be(100m + 2m);
        month.Margin.Should().Be(510m - 102m);
        month.MarginRatio.Should().Be((510m - 102m) / 510m);
    }

    [Fact]
    public async Task Revenue_is_driven_by_the_config_not_by_code_constants()
    {
        var options = Enabled();
        options.BasePlan.MonthlyPrice = 8m;
        options.Connectivity.MonthlyMinimum = 3m;
        options.ProviderCostPlans[0].MonthlyBase = 60m;
        options.ProviderCostPlans[0].IncludedActiveUsers = 10;
        options.ProviderCostPlans[0].PerAdditionalUser = 1m;
        var data = new FakeData();
        data.Usage.Add(new ProviderMonthUsage(March, "quiltt", 12));
        Pay(data, 12);

        var month = (await Service(data, options).BuildAsync(March, March, default)).Months.Single();

        month.Revenue.Should().Be(12 * 11m);
        month.ProviderCost.Should().Be(62m);
        month.Providers.Single().BreakEvenActiveUsers.Should().Be(6, "ceil(60 / 11) users already cover the 60 base inside the 10 included");
    }

    [Fact]
    public async Task Paying_tenants_who_never_used_a_provider_add_base_revenue_but_no_connectivity_revenue_or_cost()
    {
        var data = new FakeData();
        data.Usage.Add(new ProviderMonthUsage(March, "quiltt", 2));
        Pay(data, 5);

        var month = (await Service(data).BuildAsync(March, March, default)).Months.Single();

        month.PayingTenants.Should().Be(5);
        month.Revenue.Should().Be((5 * 5m) + (2 * 5m));
        month.ProviderCost.Should().Be(100m);
    }

    [Fact]
    public async Task Add_on_revenue_counts_each_tenant_once_per_add_on_whatever_the_number_of_overlapping_periods()
    {
        var data = new FakeData();
        var tenant = Guid.NewGuid();
        data.Paid.Add(new PaidTenantPeriod(tenant, D(2026, 2, 1), D(2026, 3, 10), ["plus"]));
        data.Paid.Add(new PaidTenantPeriod(tenant, D(2026, 3, 10), D(2026, 4, 10), ["plus", "pro"]));
        data.Paid.Add(new PaidTenantPeriod(Guid.NewGuid(), D(2026, 3, 1), D(2026, 4, 1), ["plus"]));

        var month = (await Service(data).BuildAsync(March, March, default)).Months.Single();

        month.PayingTenants.Should().Be(2);
        month.Revenue.Should().Be((2 * 5m) + (2 * 10m) + 25m);
    }

    [Fact]
    public async Task A_paid_period_counts_only_in_months_it_overlaps_and_is_half_open()
    {
        var data = new FakeData();
        data.Paid.Add(new PaidTenantPeriod(Guid.NewGuid(), D(2026, 2, 1), D(2026, 3, 1), []));   // ends exactly when March starts
        data.Paid.Add(new PaidTenantPeriod(Guid.NewGuid(), D(2026, 3, 31), D(2026, 4, 30), [])); // starts on March's last day

        var report = await Service(data).BuildAsync(new DateOnly(2026, 2, 1), new DateOnly(2026, 4, 1), default);

        report.Months.Select(m => (m.Month, m.PayingTenants)).Should().Equal(("2026-02", 1), ("2026-03", 1), ("2026-04", 1));
    }

    [Fact]
    public async Task A_provider_without_a_configured_plan_is_listed_and_flagged_with_no_invented_cost()
    {
        var data = new FakeData();
        data.Usage.Add(new ProviderMonthUsage(March, "simplefin", 3));

        var month = (await Service(data).BuildAsync(March, March, default)).Months.Single();

        month.Providers.Single().Should().Be(new ProviderMarginLine("simplefin", 3, false, null, 0m, null));
        month.ProviderCost.Should().Be(0m);
    }

    [Fact]
    public async Task A_month_with_no_revenue_has_no_ratio()
    {
        var month = (await Service(new FakeData()).BuildAsync(March, March, default)).Months.Single();

        month.Revenue.Should().Be(0m);
        month.MarginRatio.Should().BeNull();
        month.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task The_default_range_is_the_trailing_twelve_months_ending_now_oldest_first()
    {
        var report = await Service(new FakeData()).BuildAsync(null, null, default);

        report.Months.Should().HaveCount(12);
        report.Months[0].Month.Should().Be("2025-04");
        report.Months[^1].Month.Should().Be("2026-03");
        report.GeneratedAt.Should().Be(D(2026, 3, 20));
    }

    [Fact]
    public async Task An_inverted_or_oversized_range_is_rejected()
    {
        var service = Service(new FakeData());

        await FluentActions.Invoking(() => service.BuildAsync(new DateOnly(2026, 4, 1), new DateOnly(2026, 3, 1), default))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => service.BuildAsync(new DateOnly(2020, 1, 1), new DateOnly(2026, 3, 1), default))
            .Should().ThrowAsync<ArgumentException>();
    }

    // ── MarginCalculator additions ──────────────────────────────────────────

    [Fact]
    public void Break_even_with_separate_connectivity_is_ten_users_on_the_Quiltt_plan()
    {
        MarginCalculator.BreakEvenActiveUsers(Enabled(connectivityIncluded: false), Quiltt()).Should().Be(10);
    }

    [Fact]
    public void Break_even_with_connectivity_included_needs_twenty_users()
    {
        MarginCalculator.BreakEvenActiveUsers(Enabled(connectivityIncluded: true), Quiltt()).Should().Be(20);
    }

    [Fact]
    public void Break_even_beyond_the_included_users_uses_the_per_additional_rate()
    {
        var options = Enabled(connectivityIncluded: true);   // 5 per user
        var plan = new ProviderCostPlanOptions { Name = "X", MonthlyBase = 100m, IncludedActiveUsers = 10, PerAdditionalUser = 3m };

        // 5N >= 100 + 3(N-10) => N >= 35
        MarginCalculator.BreakEvenActiveUsers(options, plan).Should().Be(35);
        MarginCalculator.Calculate(options, plan, 35).Margin.Should().BeGreaterThanOrEqualTo(0m);
        MarginCalculator.Calculate(options, plan, 34).Margin.Should().BeLessThan(0m);
    }

    [Fact]
    public void Break_even_never_happens_when_a_user_earns_no_more_than_an_additional_user_costs()
    {
        var plan = new ProviderCostPlanOptions { Name = "X", MonthlyBase = 100m, IncludedActiveUsers = 10, PerAdditionalUser = 5m };

        MarginCalculator.BreakEvenActiveUsers(Enabled(connectivityIncluded: true), plan).Should().BeNull();
    }

    [Fact]
    public void Revenue_helper_keeps_Calculate_unchanged_for_equal_paying_and_connectivity_users()
    {
        var options = Enabled();
        MarginCalculator.Revenue(options, 7, 7).Should().Be(MarginCalculator.Calculate(options, Quiltt(), 7).Revenue);
    }
}
