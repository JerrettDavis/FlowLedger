using FlowLedger.Api.Auth;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.SharedKernel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// Billing endpoints (ADR 0024 B2): Stripe Checkout, Customer Portal and the signature-verified webhook. Mapped only when
/// <c>Billing:Mode</c> is not Disabled, so a default install exposes none of these routes and makes no call to Stripe. Checkout and portal
/// need a signed-in tenant; the webhook is anonymous by necessity (Stripe is the caller) and is authenticated solely by the Stripe signature.
/// Redirect targets and Price ids are configuration, never taken from the request.
/// </summary>
internal static class BillingEndpoints
{
    internal const string CheckoutRoute = "/api/billing/checkout";
    internal const string PortalRoute = "/api/billing/portal";
    internal const string MarginRoute = "/api/billing/margin";
    internal const string WebhookRoute = "/api/billing/stripe/webhook";
    internal const string ProviderKey = "stripe";
    internal const string SignatureHeader = "Stripe-Signature";

    /// <summary>
    /// <c>Packages</c> are <c>Billing:Packages</c> ids; <c>IncludeBasePlan</c> false sells add-ons or standalone connectivity without the base plan.
    /// A standalone package replaces the base plan, a package that extends it always brings it.
    /// </summary>
    internal sealed record CheckoutRequest(
        IReadOnlyList<string>? AddOns, bool IncludeConnectivity = true, IReadOnlyList<string>? Packages = null, bool IncludeBasePlan = true);

    internal static IEndpointRouteBuilder MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        if (app.ServiceProvider.GetRequiredService<IOptions<BillingOptions>>().Value.Mode == BillingMode.Disabled)
        {
            return app;
        }

        var group = app.MapGroup("/api/billing").WithTags("Billing");

        group.MapPost("/checkout", CheckoutAsync)
            .WithName("BillingCheckout")
            .WithSummary("Start a Stripe Checkout session for the base plan, chosen add-ons and connectivity; returns the URL to redirect to")
            .RequireAuthorization()
            .RequireRateLimiting("write");

        group.MapPost("/portal", PortalAsync)
            .WithName("BillingPortal")
            .WithSummary("Open the Stripe Customer Portal for the signed-in tenant; returns the URL to redirect to")
            .RequireAuthorization()
            .RequireRateLimiting("write");

        group.MapGet("/margin", MarginAsync)
            .WithName("BillingMarginReport")
            .WithSummary("Operator-only: per-month revenue, provider cost, margin and break-even active users from stored usage and configured prices")
            .RequireAuthorization(HouseholdPolicy.Name) // host-wide figures about every tenant: the household operator only
            .RequireRateLimiting("api");

        group.MapPost("/stripe/webhook", WebhookAsync)
            .WithName("BillingStripeWebhook")
            .WithSummary("Receive a Stripe webhook: signature verified, replay tolerant, idempotent by event id")
            .AllowAnonymous() // the Stripe signature is the sole auth mechanism
            .RequireRateLimiting("webhook");

        return app;
    }

    private static async Task<IResult> CheckoutAsync(
        CheckoutRequest? request,
        ITenantContext tenant,
        BillingCatalogue catalogue,
        IBillingStore store,
        IBillingProvider provider,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        if (!catalogue.TryBuildCheckout(
                request?.AddOns, request?.IncludeConnectivity ?? true, out var lines, out var error, request?.Packages, request?.IncludeBasePlan ?? true))
        {
            return Results.Problem(title: "Invalid selection", detail: error, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            if (await store.HasActiveSubscriptionAsync(tenant.TenantId, ct))
            {
                return Results.Problem(
                    title: "Already subscribed",
                    detail: "This account already has a subscription. Use the billing portal to change it.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var customerId = await store.FindCustomerAsync(tenant.TenantId, ct);
            if (customerId is null)
            {
                var created = await provider.CreateCustomerAsync(await store.CustomerIdempotencyKeyAsync(tenant.TenantId, ct), ct);
                customerId = await store.SaveCustomerAsync(tenant.TenantId, created, ct);
            }

            var url = await provider.CreateCheckoutSessionAsync(customerId, lines, ct);
            return Results.Ok(new { url = url.AbsoluteUri });
        }
        catch (BillingTenantUnknownException)
        {
            return Results.Problem(title: "Account not ready for billing", detail: "This tenant is not in the tenant directory yet.", statusCode: StatusCodes.Status409Conflict);
        }
        catch (BillingProviderException ex)
        {
            return ProviderUnavailable(logs, ex);
        }
    }

    private static readonly Action<ILogger, string, Exception?> ProviderFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(2, nameof(ProviderFailed)), "The payment processor call failed ({Cause}).");

    /// <summary>Logs only the cause type, never the processor message (it can echo request detail), and answers a fixed 502.</summary>
    private static IResult ProviderUnavailable(ILoggerFactory logs, BillingProviderException ex)
    {
        ProviderFailed(logs.CreateLogger("FlowLedger.Billing"), ex.InnerException?.GetType().Name ?? ex.GetType().Name, null);
        return Results.Problem(title: "Payment processor unavailable", statusCode: StatusCodes.Status502BadGateway);
    }

    /// <summary><c>GET /api/billing/margin?from=2026-01&amp;to=2026-12</c>: months are <c>yyyy-MM</c>; both default to the trailing 12 months.</summary>
    private static async Task<IResult> MarginAsync(string? from, string? to, [FromServices] ConnectivityMarginService margin, CancellationToken ct)
    {
        if (!TryParseMonth(from, out var first) || !TryParseMonth(to, out var last))
        {
            return Results.Problem(title: "Invalid month", detail: "Months are written yyyy-MM, for example 2026-03.", statusCode: StatusCodes.Status400BadRequest);
        }

        return margin.Validate(first, last) is { } problem
            ? Results.Problem(title: "Invalid range", detail: problem, statusCode: StatusCodes.Status400BadRequest)
            : Results.Ok(await margin.BuildAsync(first, last, ct));
    }

    private static bool TryParseMonth(string? text, out DateOnly? month)
    {
        month = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!DateOnly.TryParseExact(text + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        month = parsed;
        return true;
    }

    private static async Task<IResult> PortalAsync(ITenantContext tenant, IBillingStore store, IBillingProvider provider, ILoggerFactory logs, CancellationToken ct)
    {
        try
        {
            if (await store.FindCustomerAsync(tenant.TenantId, ct) is not { } customerId)
            {
                return Results.Problem(title: "No billing account", detail: "Subscribe first; there is nothing to manage yet.", statusCode: StatusCodes.Status409Conflict);
            }

            var url = await provider.CreatePortalSessionAsync(customerId, ct);
            return Results.Ok(new { url = url.AbsoluteUri });
        }
        catch (BillingProviderException ex)
        {
            return ProviderUnavailable(logs, ex);
        }
    }

    private static readonly Action<ILogger, string, string, string, Exception?> Handled = LoggerMessage.Define<string, string, string>(
        LogLevel.Information, new EventId(1, nameof(Handled)), "Billing webhook {EventId} ({EventType}) {Outcome}.");

    private static async Task<IResult> WebhookAsync(
        HttpRequest request,
        IBillingProvider provider,
        IBillingStore store,
        WebhookAbuseLimiter abuse,
        IWebhookTelemetry telemetry,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        // Raw bytes, bounded before any buffering or HMAC work: the signature covers the exact body.
        var body = await WebhookBody.ReadBoundedAsync(request.Body, WebhookBody.MaxBytes, ct);
        if (body is null)
        {
            telemetry.Record(ProviderKey, "too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        BillingWebhookEvent evt;
        try
        {
            evt = provider.VerifyWebhook(body, request.Headers[SignatureHeader].ToString());
        }
        catch (BillingWebhookSignatureException)
        {
            telemetry.Record(ProviderKey, "invalid_signature");
            return abuse.AllowInvalidResponse(ProviderKey, request.HttpContext.Connection.RemoteIpAddress?.ToString())
                ? Results.Unauthorized()
                : WebhookAbuse.TooManyRequests(request.HttpContext);
        }
        catch (BillingWebhookPayloadException)
        {
            return Results.Problem(title: "Malformed webhook payload", statusCode: StatusCodes.Status400BadRequest);
        }

        if (!abuse.AllowVerifiedDelivery(ProviderKey))
        {
            telemetry.Record(ProviderKey, "rate_limited");
            return WebhookAbuse.TooManyRequests(request.HttpContext);
        }

        // A failure here (database down) is a 500 on purpose: the event id was not claimed, so Stripe redelivers it.
        var outcome = await store.ApplyAsync(evt, ct);
        var label = outcome.ToString().ToLowerInvariant();
        telemetry.Record(ProviderKey, label);
        Handled(loggers.CreateLogger("FlowLedger.Billing.Webhook"), evt.EventId, evt.Type, label, null);
        return Results.Ok(new { outcome = label });
    }
}
