namespace FlowLedger.Application.Features.Billing;

/// <summary>One month of revenue against provider cost for a given number of active users. <see cref="MarginRatio"/> is null when there is no revenue.</summary>
internal sealed record MarginReport(int ActiveUsers, decimal Revenue, decimal ProviderCost, decimal Margin, decimal? MarginRatio);

/// <summary>
/// Compares monthly revenue with a provider's cost plan so prices can be revisited (ADR 0024). Pure and <c>decimal</c> throughout.
/// Each active user pays the base plan, plus the connectivity minimum unless connectivity is included in the base plan; add-on
/// and package subscribers (by id) pay their price on top, and connectivity-only subscribers pay the connectivity price alone.
/// </summary>
internal static class MarginCalculator
{
    /// <summary>The provider bill: the base covers the included users, every further active user adds the per-user rate. Zero users still owes the base.</summary>
    public static decimal ProviderCost(ProviderCostPlanOptions plan, int activeUsers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(activeUsers);
        return plan.MonthlyBase + (Math.Max(0, activeUsers - plan.IncludedActiveUsers) * plan.PerAdditionalUser);
    }

    /// <summary>
    /// Monthly revenue: every paying tenant pays the base plan; the connectivity minimum is charged per connectivity user (the tenants that
    /// actually used a provider) unless it is included in the base plan; add-on subscribers pay their add-on price on top.
    /// </summary>
    public static decimal Revenue(
        BillingOptions billing,
        int payingUsers,
        int connectivityUsers,
        IReadOnlyDictionary<string, int>? addOnSubscribers = null,
        IReadOnlyDictionary<string, int>? packageSubscribers = null,
        int connectivityOnlyUsers = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(payingUsers);
        ArgumentOutOfRangeException.ThrowIfNegative(connectivityUsers);
        ArgumentOutOfRangeException.ThrowIfNegative(connectivityOnlyUsers);

        // Connectivity on top of the base plan is its own line unless the base plan includes it; a connectivity-only subscriber (no base plan)
        // always pays the connectivity price, whatever Included says about the base plan.
        var revenue = (payingUsers * billing.BasePlan.MonthlyPrice)
            + (billing.Connectivity.Included ? 0m : connectivityUsers * billing.Connectivity.MonthlyMinimum)
            + (connectivityOnlyUsers * billing.Connectivity.MonthlyMinimum);
        foreach (var package in billing.Packages)
        {
            if (package.Id is { } packageId && packageSubscribers is not null && packageSubscribers.TryGetValue(packageId, out var count))
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(packageSubscribers));
                revenue += count * package.MonthlyPrice;
            }
        }

        foreach (var addOn in billing.AddOns)
        {
            if (addOn.Id is { } id && addOnSubscribers is not null && addOnSubscribers.TryGetValue(id, out var count))
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(addOnSubscribers));
                revenue += count * addOn.MonthlyPrice;
            }
        }

        return revenue;
    }

    public static MarginReport Calculate(
        BillingOptions billing, ProviderCostPlanOptions plan, int activeUsers, IReadOnlyDictionary<string, int>? addOnSubscribers = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(activeUsers);

        var revenue = Revenue(billing, activeUsers, activeUsers, addOnSubscribers);
        var cost = ProviderCost(plan, activeUsers);
        var margin = revenue - cost;
        return new MarginReport(activeUsers, revenue, cost, margin, revenue == 0m ? null : margin / revenue);
    }

    /// <summary>
    /// The fewest active users (each paying the base plan plus the connectivity minimum, add-ons ignored) at which revenue covers this plan's
    /// bill, or null when no number of users ever does (a user earns no more than an additional user costs). Zero when the plan costs nothing.
    /// </summary>
    public static int? BreakEvenActiveUsers(BillingOptions billing, ProviderCostPlanOptions plan)
    {
        var perUser = billing.BasePlan.MonthlyPrice + (billing.Connectivity.Included ? 0m : billing.Connectivity.MonthlyMinimum);
        if (plan.MonthlyBase <= 0m)
        {
            return 0;
        }

        if (perUser <= 0m)
        {
            return null;
        }

        var withinIncluded = (int)Math.Ceiling(plan.MonthlyBase / perUser);
        if (withinIncluded <= plan.IncludedActiveUsers)
        {
            return withinIncluded;
        }

        if (perUser <= plan.PerAdditionalUser)
        {
            return null;
        }

        var beyond = (int)Math.Ceiling((plan.MonthlyBase - (plan.IncludedActiveUsers * plan.PerAdditionalUser)) / (perUser - plan.PerAdditionalUser));
        return Math.Max(beyond, plan.IncludedActiveUsers + 1);
    }
}
