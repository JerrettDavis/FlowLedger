using System.Globalization;

namespace FlowLedger.Application.Features.Alerts;

/// <summary>Alert text is built on API and worker hosts whose invariant currency symbol is U+00A4.
/// Use the source currency when known and FlowLedger's USD default for currency-free budgets and goals.</summary>
internal static class AlertMoney
{
    public static string Format(decimal amount, string currency = "USD") =>
        currency == "USD"
            ? amount.ToString("C0", CultureInfo.GetCultureInfo("en-US"))
            : string.Create(CultureInfo.InvariantCulture, $"{currency} {amount:N0}");
}

internal sealed record BudgetUsage(string Category, decimal Limit, decimal Spent);

internal sealed record GoalProgress(string Name, decimal Target, decimal Saved, DateOnly? TargetDate);

/// <param name="Kind">The wire kind for activity alerts (e.g. <c>goal_slipping</c>, <c>low_balance</c>); null for the budget and past-date goal alerts.</param>
public sealed record Alert(string Severity, string Title, string Detail, string? Kind = null);

/// <summary>Pure rules that turn budget and goal state into user-facing alerts (no I/O).</summary>
internal static class AlertBuilder
{
    public const decimal WarnAtPercent = 80m;

    public static IReadOnlyList<Alert> Build(IEnumerable<BudgetUsage> budgets, IEnumerable<GoalProgress> goals, DateOnly today)
    {
        var alerts = new List<Alert>();

        foreach (var b in budgets.Where(b => b.Limit > 0))
        {
            var pct = b.Spent / b.Limit * 100m;
            if (b.Spent > b.Limit)
            {
                alerts.Add(new Alert("error", $"{b.Category} is over budget",
                    $"Spent {AlertMoney.Format(b.Spent)} of {AlertMoney.Format(b.Limit)} this month ({AlertMoney.Format(b.Spent - b.Limit)} over)."));
            }
            else if (pct >= WarnAtPercent)
            {
                alerts.Add(new Alert("warning", $"{b.Category} budget is {pct:0}% used",
                    $"{AlertMoney.Format(b.Limit - b.Spent)} left this month."));
            }
        }

        foreach (var g in goals.Where(g => g.Saved < g.Target && g.TargetDate is { } d && d < today))
        {
            alerts.Add(new Alert("warning", $"Goal \"{g.Name}\" is past its target date",
                $"{AlertMoney.Format(g.Target - g.Saved)} still to save."));
        }

        return alerts
            .OrderBy(a => a.Severity == "error" ? 0 : 1)
            .ToList();
    }
}
