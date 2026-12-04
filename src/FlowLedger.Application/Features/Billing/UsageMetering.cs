using FlowLedger.Application.Abstractions;

namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// Records that a tenant was an active user of a provider in a month (ADR 0024 B3). A tenant counts once per provider per month, whenever
/// at least one provider sync succeeded in it. Idempotent and best effort: it never carries personal data (the store keys on the directory
/// tenant reference) and a failure to record must never fail a sync.
/// </summary>
internal interface IUsageMeter
{
    Task RecordActiveAsync(Guid tenant, string provider, DateTimeOffset at, CancellationToken ct);
}


/// <summary>How many distinct tenants were active on <see cref="Provider"/> in <see cref="Month"/> (the first day of the UTC month).</summary>
internal sealed record ProviderMonthUsage(DateOnly Month, string Provider, int ActiveTenants);


/// <summary>
/// One tenant's paid period and the add-ons that tenant holds. The tenant is anonymous (a directory reference that never leaves the
/// process), so the same tenant can be counted once per month however many periods overlap it.
/// </summary>
internal sealed record PaidTenantPeriod(Guid TenantRef, DateTimeOffset Start, DateTimeOffset End, IReadOnlyCollection<string> AddOnIds)
{
    /// <summary>The <c>Billing:Packages</c> ids the tenant holds.</summary>
    public IReadOnlyCollection<string> PackageIds { get; init; } = [];

    /// <summary>False for a tenant whose subscription has no base-plan line (a standalone package or connectivity-only), who therefore does not pay the base price.</summary>
    public bool HasBasePlan { get; init; } = true;
}


/// <summary>The stored data the operator margin report is built from (directory store; read-only).</summary>
internal interface IMarginDataSource
{
    /// <summary>Per provider and month, the distinct active tenants for months in <c>[from, to]</c>.</summary>
    Task<IReadOnlyList<ProviderMonthUsage>> ReadUsageAsync(DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>Distinct tenants active on any provider per month in <c>[from, to]</c>.</summary>
    Task<IReadOnlyDictionary<DateOnly, int>> ReadActiveTenantsAsync(DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>Paid periods overlapping the span from the first day of <paramref name="from"/> to the end of <paramref name="to"/>.</summary>
    Task<IReadOnlyList<PaidTenantPeriod>> ReadPaidPeriodsAsync(DateOnly from, DateOnly to, CancellationToken ct);
}


/// <summary>One provider's line in a month: its usage against the configured cost plan.</summary>
internal sealed record ProviderMarginLine(
    string Provider, int ActiveUsers, bool PlanConfigured, string? PlanName, decimal ProviderCost, int? BreakEvenActiveUsers)
{
    /// <summary>Users the plan's base fee covers; null when no plan is configured.</summary>
    public int? IncludedActiveUsers { get; init; }

    /// <summary>One of <see cref="ProviderCapacity"/>: whether active users are within, nearing or past the plan's included users.</summary>
    public string CapacityStatus { get; init; } = ProviderCapacity.Ok;
}


/// <summary>One month of the operator margin report.</summary>
internal sealed record MonthlyMargin(
    string Month, int PayingTenants, int ActiveUsers, decimal Revenue, decimal ProviderCost, decimal Margin, decimal? MarginRatio,
    IReadOnlyList<ProviderMarginLine> Providers);


/// <summary>The operator margin report: <see cref="Months"/> are oldest first and each is complete for its month.</summary>
internal sealed record ConnectivityMarginReport(DateTimeOffset GeneratedAt, IReadOnlyList<MonthlyMargin> Months);


/// <summary>
/// Operator-only margin report (ADR 0024 B3): stored usage and paid periods against the configured plan prices and provider cost plans.
/// Every number is configuration or stored data; the arithmetic is <see cref="MarginCalculator"/>. Revenue assumes list prices (the
/// configured plan and connectivity prices, and each tenant's add-ons as last stored); it is a planning figure, not an accounting one.
/// </summary>
internal sealed class ConnectivityMarginService(BillingOptions options, IMarginDataSource data, TimeProvider time)
{
    public const int DefaultMonths = 12;
    public const int MaxMonths = 36;

    /// <summary>Why <c>[from, to]</c> cannot be reported (inverted, or wider than <see cref="MaxMonths"/>), or null when it can.</summary>
    public string? Validate(DateOnly? from, DateOnly? to) => Resolve(from, to, out _, out _);

    /// <summary>Builds the report for months in <c>[from, to]</c> (both default to the trailing <see cref="DefaultMonths"/> months ending this one).</summary>
    /// <exception cref="RequestValidationException">The range is inverted or wider than <see cref="MaxMonths"/>.</exception>
    public async Task<ConnectivityMarginReport> BuildAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (Resolve(from, to, out var first, out var last) is { } problem)
        {
            throw new RequestValidationException("range", problem);
        }

        var now = time.GetUtcNow();
        var usage = await data.ReadUsageAsync(first, last, ct);
        var active = await data.ReadActiveTenantsAsync(first, last, ct);
        var paid = await data.ReadPaidPeriodsAsync(first, last, ct);

        var months = new List<MonthlyMargin>();
        for (var month = first; month <= last; month = month.AddMonths(1))
        {
            months.Add(BuildMonth(month, usage.Where(u => u.Month == month).ToList(), active.GetValueOrDefault(month), paid));
        }

        return new ConnectivityMarginReport(now, months);
    }

    private string? Resolve(DateOnly? from, DateOnly? to, out DateOnly first, out DateOnly last)
    {
        last = Normalise(to ?? DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime));
        first = Normalise(from ?? last.AddMonths(-(DefaultMonths - 1)));
        if (first > last)
        {
            return "'from' must not be after 'to'.";
        }

        return MonthsBetween(first, last) > MaxMonths ? $"At most {MaxMonths} months can be reported at once." : null;
    }

    private MonthlyMargin BuildMonth(DateOnly month, List<ProviderMonthUsage> usage, int activeUsers, IReadOnlyList<PaidTenantPeriod> paid)
    {
        var start = new DateTimeOffset(month.Year, month.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddMonths(1);
        var paying = paid.Where(p => p.End > p.Start && p.Start < end && p.End > start).ToList();
        var payingTenants = paying.Select(p => p.TenantRef).Distinct().Count();
        var baseHolders = paying.Where(p => p.HasBasePlan).Select(p => p.TenantRef).Distinct().Count();
        var packages = paying.GroupBy(p => p.TenantRef)
            .SelectMany(g => g.SelectMany(p => p.PackageIds).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var addOns = paying.GroupBy(p => p.TenantRef)
            .SelectMany(g => g.SelectMany(p => p.AddOnIds).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var lines = usage.OrderBy(u => u.Provider, StringComparer.OrdinalIgnoreCase).Select(u =>
        {
            var plan = options.ProviderCostPlans.FirstOrDefault(p => string.Equals(p.Name, u.Provider, StringComparison.OrdinalIgnoreCase));
            return plan is null
                ? new ProviderMarginLine(u.Provider, u.ActiveTenants, false, null, 0m, null)
                : new ProviderMarginLine(u.Provider, u.ActiveTenants, true, plan.Name, MarginCalculator.ProviderCost(plan, u.ActiveTenants), MarginCalculator.BreakEvenActiveUsers(options, plan))
                {
                    IncludedActiveUsers = plan.IncludedActiveUsers,
                    CapacityStatus = ProviderCapacity.Assess(plan, u.ActiveTenants),
                };
        }).ToList();

        var revenue = MarginCalculator.Revenue(options, baseHolders, activeUsers, addOns, packages);
        var cost = lines.Sum(l => l.ProviderCost);
        var margin = revenue - cost;
        return new MonthlyMargin(
            month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture), payingTenants, activeUsers, revenue, cost, margin,
            revenue == 0m ? null : margin / revenue, lines);
    }

    private static DateOnly Normalise(DateOnly date) => new(date.Year, date.Month, 1);

    private static int MonthsBetween(DateOnly first, DateOnly last) => ((last.Year - first.Year) * 12) + last.Month - first.Month + 1;
}
