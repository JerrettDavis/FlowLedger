namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// Whether a provider's active users are approaching the users its cost plan includes (for Quiltt, 50), so the operator can budget the
/// per-user overage before it bills (#318). Pure; the threshold is <see cref="ProviderCostPlanOptions.CapacityAlertPercent"/>.
/// </summary>
internal static class ProviderCapacity
{
    public const string Ok = "ok";
    public const string Near = "near";
    public const string Over = "over";

    public static string Assess(ProviderCostPlanOptions plan, int activeUsers)
    {
        if (plan.IncludedActiveUsers <= 0 || plan.CapacityAlertPercent <= 0)
        {
            return Ok;
        }

        if (activeUsers > plan.IncludedActiveUsers)
        {
            return Over;
        }

        return (long)activeUsers * 100 >= (long)plan.IncludedActiveUsers * plan.CapacityAlertPercent ? Near : Ok;
    }
}
