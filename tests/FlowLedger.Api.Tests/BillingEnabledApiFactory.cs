using Microsoft.AspNetCore.Hosting;
using Npgsql;

namespace FlowLedger.Api.Tests;

/// <summary>
/// Production host with <c>Billing:Mode=Enabled</c> and the tenant directory on (ADR 0024 B2): boots the real DI graph, maps the billing
/// routes and lets the route sweep see them. Test-mode shaped values only; the directory is a separate database name on the test container
/// and is never connected to (no migration service runs in Production, and the sweep never reaches a handler that needs it).
/// </summary>
public sealed class BillingEnabledApiFactory : FlowLedgerApiFactory
{
    public const string StripeWebhookSecret = "whsec_billing_enabled_factory";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("RateLimiting:FailedAuthPerIpPerMinute", "100000");
        builder.UseSetting("RateLimiting:GlobalPerIpPerMinute", "100000");

        var directory = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "flowledger_directory_unused" }.ConnectionString;
        builder.UseSetting("TenantProtection:Directory", "true");
        builder.UseSetting("TenantProtection:DirectoryKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 11)).ToArray()));
        builder.UseSetting("ConnectionStrings:directory", directory);

        builder.UseSetting("Billing:Mode", "Enabled");
        builder.UseSetting("Billing:Stripe:SecretKey", "sk_test_billing_enabled_factory");
        builder.UseSetting("Billing:Stripe:WebhookSecret", StripeWebhookSecret);
        builder.UseSetting("Billing:Stripe:SuccessUrl", "https://flow.example.test/ok");
        builder.UseSetting("Billing:Stripe:CancelUrl", "https://flow.example.test/cancel");
        builder.UseSetting("Billing:Stripe:PortalReturnUrl", "https://flow.example.test/settings");
        builder.UseSetting("Billing:BasePlan:PriceId", "price_base");
        builder.UseSetting("Billing:AddOns:0:PriceId", "price_tax");
        builder.UseSetting("Billing:Packages:0:PriceId", "price_business");
        builder.UseSetting("Billing:Packages:1:PriceId", "price_premium");
        builder.UseSetting("Billing:Connectivity:PriceId", "price_conn");
    }
}
