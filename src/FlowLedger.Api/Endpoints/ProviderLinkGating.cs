using FlowLedger.Application.Features.Billing;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// ADR 0024 B3: linking a new provider connection (a billable provider call) needs an active connectivity subscription. Without one the
/// endpoint answers a structured 402 the UI can render with a link to checkout, and nothing is called. While <c>Billing:Mode</c> is
/// Disabled (the default) the gate is open and <see cref="Blocked"/> is always false, so the endpoint behaves exactly as before.
/// </summary>
internal static class ProviderLinkGating
{
    /// <summary>True when the tenant may not link a provider right now.</summary>
    internal static bool Blocked(IProviderSyncGate gate, Guid tenant) => gate.Enabled && !gate.Allows(tenant);

    internal static IResult SubscriptionRequired() => Results.Problem(
        title: "Subscription required",
        detail: "Linking a bank needs an active connectivity subscription. Subscribe to continue; your existing data stays available.",
        statusCode: StatusCodes.Status402PaymentRequired,
        extensions: new Dictionary<string, object?>
        {
            ["code"] = ProviderSyncPause.SubscriptionRequiredCode,
            ["checkoutRoute"] = BillingEndpoints.CheckoutRoute,
            ["reason"] = ProviderSyncPause.Reason,
        });
}
