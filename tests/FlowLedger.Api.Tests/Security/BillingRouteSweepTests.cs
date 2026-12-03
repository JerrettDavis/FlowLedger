using System.Net;
using System.Net.Http.Json;
using FlowLedger.Api.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Security;

/// <summary>
/// ADR 0024 B2 on the real Program: with billing Enabled the three billing routes appear, and the only new anonymous route is the
/// signature-verified Stripe webhook (the reviewed allow-list in <see cref="RouteAuthorizationSweepTests"/> stays the default-install truth).
/// </summary>
[Collection("ApiIntegration")]
public sealed class BillingRouteSweepTests(BillingEnabledApiFactory enabled, FailClosedApiFactory disabled)
{
    private static List<(string Key, bool Anonymous)> Routes(IServiceProvider services) =>
        [.. services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(m => ($"{m.ToUpperInvariant()} /{e.RoutePattern.RawText!.TrimStart('/')}", e.Metadata.GetMetadata<IAllowAnonymous>() is not null)))];

    [Fact]
    public void The_default_install_maps_no_billing_route()
    {
        Routes(disabled.Services).Where(r => r.Key.Contains("/api/billing", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public void With_billing_Enabled_exactly_five_billing_routes_exist_and_only_the_webhook_is_anonymous()
    {
        var billing = Routes(enabled.Services).Where(r => r.Key.Contains("/api/billing", StringComparison.Ordinal)).ToList();

        billing.Select(r => r.Key).Should().BeEquivalentTo(
            $"POST {BillingEndpoints.CheckoutRoute}", $"POST {BillingEndpoints.PortalRoute}", $"POST {BillingEndpoints.WebhookRoute}", "GET /api/billing/margin",
            $"GET {BillingStatusEndpoints.StatusRoute}");
        billing.Where(r => r.Anonymous).Select(r => r.Key).Should().Equal($"POST {BillingEndpoints.WebhookRoute}");
    }

    [Fact]
    public void The_enabled_anonymous_set_is_the_default_set_plus_only_the_webhook()
    {
        var defaults = Routes(disabled.Services).Where(r => r.Anonymous).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withBilling = Routes(enabled.Services).Where(r => r.Anonymous).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        withBilling.Except(defaults).Should().Equal($"POST {BillingEndpoints.WebhookRoute}");
        defaults.Except(withBilling).Should().BeEmpty();
    }

    /// <summary>#309: tax is a separate paid add-on, so no tax route may sit outside the gated group (profile, estimate, paystub projection and anything added later under /api/tax).</summary>
    [Fact]
    public void Every_tax_route_carries_the_tax_estimator_feature_requirement()
    {
        var tax = disabled.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/tax", StringComparison.OrdinalIgnoreCase))
            .ToList();

        tax.Should().HaveCountGreaterThanOrEqualTo(4);
        tax.Where(e => e.Metadata.GetMetadata<FlowLedger.Application.Features.Billing.RequiresFeatureAttribute>()?.FeatureKey != "tax.estimator")
            .Select(e => e.RoutePattern.RawText).Should().BeEmpty();
    }

    [Fact]
    public async Task Checkout_portal_and_status_reject_missing_and_wrong_credentials()
    {
        var anonymous = enabled.CreateClient();
        var wrongKey = enabled.CreateClient();
        wrongKey.DefaultRequestHeaders.Add("Authorization", "Bearer definitely-not-the-key");

        foreach (var client in new[] { anonymous, wrongKey })
        {
            (await client.PostAsJsonAsync(BillingEndpoints.CheckoutRoute, new { })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.PostAsync(BillingEndpoints.PortalRoute, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.GetAsync(BillingStatusEndpoints.StatusRoute)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task The_operator_margin_report_needs_credentials_and_is_forbidden_to_any_tenant_but_the_household()
    {
        var anonymous = enabled.CreateClient();
        var wrongKey = enabled.CreateClient();
        wrongKey.DefaultRequestHeaders.Add("Authorization", "Bearer definitely-not-the-key");
        foreach (var client in new[] { anonymous, wrongKey })
        {
            (await client.GetAsync("/api/billing/margin")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var stranger = enabled.CreateAuthenticatedClient(Guid.NewGuid());
        (await stranger.GetAsync("/api/billing/margin")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_webhook_is_reachable_without_credentials_but_refuses_an_unsigned_body()
    {
        var response = await enabled.CreateClient().PostAsync(BillingEndpoints.WebhookRoute, new StringContent("{}"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "authenticated by the Stripe signature alone: missing signature is refused by the handler");
    }
}
