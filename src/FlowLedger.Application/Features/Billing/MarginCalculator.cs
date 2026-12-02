namespace FlowLedger.Application.Features.Billing;

/// <summary>One month of revenue against provider cost for a given number of active users. <see cref="MarginRatio"/> is null when there is no revenue.</summary>
internal sealed record MarginReport(int ActiveUsers, decimal Revenue, decimal ProviderCost, decimal Margin, decimal? MarginRatio);

/// <summary>
/// Compares monthly revenue with a provider's cost plan so prices can be revisited (ADR 0024). Pure and <c>decimal</c> throughout.
/// Each active user pays the base plan, plus the connectivity minimum unless connectivity is included in the base plan; add-on
/// subscribers (by add-on id) pay their add-on price on top.
/// </summary>
internal static class MarginCalculator
{
    /// <summary>The provider bill: the base covers the included users, every further active user adds the per-user rate. Zero users still owes the base.</summary>
    public static decimal ProviderCost(ProviderCostPlanOptions plan, int activeUsers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(activeUsers);
        return plan.MonthlyBase + (Math.Max(0, activeUsers - plan.IncludedActiveUsers) * plan.PerAdditionalUser);
    }

    public static MarginReport Calculate(
        BillingOptions billing, ProviderCostPlanOptions plan, int activeUsers, IReadOnlyDictionary<string, int>? addOnSubscribers = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(activeUsers);

        var perUser = billing.BasePlan.MonthlyPrice + (billing.Connectivity.Included ? 0m : billing.Connectivity.MonthlyMinimum);
        var revenue = activeUsers * perUser;
        foreach (var addOn in billing.AddOns)
        {
            if (addOn.Id is { } id && addOnSubscribers is not null && addOnSubscribers.TryGetValue(id, out var count))
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(addOnSubscribers));
                revenue += count * addOn.MonthlyPrice;
            }
        }

        var cost = ProviderCost(plan, activeUsers);
        var margin = revenue - cost;
        return new MarginReport(activeUsers, revenue, cost, margin, revenue == 0m ? null : margin / revenue);
    }
}
