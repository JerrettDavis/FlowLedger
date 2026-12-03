using FlowLedger.Application.Features.Billing;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// The signed-in tenant's subscription view (ADR 0024 B4): plan, add-ons, connectivity, paid-through date, release-train coverage and per-feature
/// access. Mapped only when <c>Billing:Mode</c> is not Disabled, so a default install exposes no billing route. Read-only and tenant-scoped through the
/// request's licence lookup; the body carries no processor ids, price ids or secrets.
/// </summary>
internal static class BillingStatusEndpoints
{
    internal const string StatusRoute = "/api/billing/status";

    internal static IEndpointRouteBuilder MapBillingStatusEndpoints(this IEndpointRouteBuilder app)
    {
        if (app.ServiceProvider.GetRequiredService<IOptions<BillingOptions>>().Value.Mode == BillingMode.Disabled)
        {
            return app;
        }

        app.MapGet(StatusRoute, (SubscriptionStatusService status) => Results.Ok(status.Current()))
            .WithTags("Billing")
            .WithName("BillingStatus")
            .WithSummary("The signed-in tenant's plan, add-ons, connectivity, paid-through date, release-train coverage and per-feature access")
            .RequireAuthorization()
            .RequireRateLimiting("api");

        return app;
    }
}
