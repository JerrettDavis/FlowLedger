using System.Text;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.Billing;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static FlowLedger.Infrastructure.Tests.Billing.StripeFixtures;

namespace FlowLedger.Infrastructure.Tests.Billing;

/// <summary>ADR 0024 B2: webhook signature verification (replay window included) and event normalisation. No network, no Stripe account.</summary>
public sealed class StripeBillingProviderTests
{
    private static readonly DateTimeOffset Jan = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    private static StripeBillingProvider Provider(BillingOptions? options = null, DateTimeOffset? now = null)
    {
        options ??= Options();
        return new StripeBillingProvider(options, new BillingCatalogue(options), TestClock.At(now ?? Now));
    }

    private static BillingWebhookEvent Verify(StripeBillingProvider provider, string body, string? header) =>
        provider.VerifyWebhook(Encoding.UTF8.GetBytes(body), header);

    private static string Paid(string id = "evt_1") => InvoicePaid(id, "cus_1", "sub_1", Now, Jan, Feb);

    // ── signature ────────────────────────────────────────────────────────────

    [Fact]
    public void A_correctly_signed_event_is_accepted_and_normalised()
    {
        var body = Paid();

        var evt = Verify(Provider(), body, Sign(body, Now));

        evt.Kind.Should().Be(BillingEventKind.InvoicePaid);
        evt.EventId.Should().Be("evt_1");
        evt.CustomerId.Should().Be("cus_1");
        evt.SubscriptionId.Should().Be("sub_1");
        evt.PeriodStart.Should().Be(Jan);
        evt.PeriodEnd.Should().Be(Feb);
    }

    [Fact]
    public void A_missing_or_blank_signature_header_is_refused()
    {
        var provider = Provider();

        foreach (var header in new string?[] { null, "", "   " })
        {
            var act = () => Verify(provider, Paid(), header);
            act.Should().Throw<BillingWebhookSignatureException>();
        }
    }

    [Fact]
    public void A_tampered_body_is_refused()
    {
        var body = Paid();
        var header = Sign(body, Now);

        var act = () => Verify(Provider(), body.Replace("cus_1", "cus_2", StringComparison.Ordinal), header);

        act.Should().Throw<BillingWebhookSignatureException>();
    }

    [Fact]
    public void A_signature_made_with_another_secret_is_refused()
    {
        var body = Paid();

        var act = () => Verify(Provider(), body, Sign(body, Now, secret: "whsec_someone_else"));

        act.Should().Throw<BillingWebhookSignatureException>();
    }

    [Fact]
    public void Garbage_signature_headers_are_refused()
    {
        var provider = Provider();

        foreach (var header in new[] { "nonsense", "t=abc,v1=00", "v1=deadbeef", $"t={Now.ToUnixTimeSeconds()}" })
        {
            var act = () => Verify(provider, Paid(), header);
            act.Should().Throw<BillingWebhookSignatureException>(header);
        }
    }

    [Fact]
    public void A_validly_signed_but_stale_delivery_is_refused_as_a_replay()
    {
        var body = Paid();
        var header = Sign(body, Now.AddMinutes(-10));   // tolerance is 5 minutes

        var act = () => Verify(Provider(), body, header);

        act.Should().Throw<BillingWebhookSignatureException>();
    }

    [Fact]
    public void A_validly_signed_delivery_from_the_future_is_refused()
    {
        var body = Paid();

        var act = () => Verify(Provider(), body, Sign(body, Now.AddMinutes(10)));

        act.Should().Throw<BillingWebhookSignatureException>();
    }

    [Fact]
    public void A_delivery_inside_the_tolerance_is_accepted_and_the_tolerance_is_configurable()
    {
        var body = Paid();
        var header = Sign(body, Now.AddMinutes(-4));

        Verify(Provider(), body, header).EventId.Should().Be("evt_1");

        var tight = Options();
        tight.Stripe.WebhookToleranceSeconds = 30;
        var act = () => Verify(Provider(tight), body, header);
        act.Should().Throw<BillingWebhookSignatureException>();
    }

    [Fact]
    public void During_secret_rotation_any_matching_v1_signature_is_accepted()
    {
        var body = Paid();
        var rotated = Sign(body, Now, secret: "whsec_old") + "," + Sign(body, Now).Split(',')[1];

        Verify(Provider(), body, rotated).EventId.Should().Be("evt_1");
    }

    [Fact]
    public void The_exceptions_never_carry_the_secret_the_signature_or_the_body()
    {
        var body = Paid();
        var header = Sign(body, Now, secret: "whsec_someone_else");

        var ex = Record.Exception(() => Verify(Provider(), body, header));

        ex.Should().NotBeNull();
        var text = ex!.ToString();
        text.Should().NotContain(WebhookSecret).And.NotContain(SecretKey).And.NotContain(header).And.NotContain("cus_1");
    }

    [Fact]
    public void A_signed_but_unreadable_body_is_a_payload_error_not_a_signature_error()
    {
        const string body = "not json at all";

        var act = () => Verify(Provider(), body, Sign(body, Now));

        act.Should().Throw<BillingWebhookPayloadException>();
    }

    // ── normalisation ────────────────────────────────────────────────────────

    [Fact]
    public void Unhandled_event_types_are_normalised_to_Other()
    {
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "evt_x",
            ["type"] = "charge.refunded",
            ["created"] = Now.ToUnixTimeSeconds(),
            ["data"] = new System.Text.Json.Nodes.JsonObject { ["object"] = new System.Text.Json.Nodes.JsonObject { ["customer"] = "cus_1" } },
        }.ToJsonString();

        Verify(Provider(), body, Sign(body, Now)).Kind.Should().Be(BillingEventKind.Other);
    }

    [Fact]
    public void The_tenant_is_never_read_from_metadata_or_client_reference()
    {
        var body = CheckoutCompleted("evt_c", "cus_1", "sub_1", Now, metadataTenant: "11111111-1111-1111-1111-111111111111");

        var evt = Verify(Provider(), body, Sign(body, Now));

        evt.Kind.Should().Be(BillingEventKind.CheckoutCompleted);
        evt.CustomerId.Should().Be("cus_1");
        evt.ToString().Should().NotContain("11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public void A_subscription_event_maps_item_prices_to_add_ons_and_connectivity_and_reads_the_item_period()
    {
        var body = SubscriptionUpdated("evt_s", "cus_1", "sub_1", "active", Now, Jan, Feb, prices: ["price_base", "price_plus", "price_conn", "price_unrelated"]);

        var evt = Verify(Provider(), body, Sign(body, Now));

        evt.Kind.Should().Be(BillingEventKind.SubscriptionChanged);
        evt.Status.Should().Be("active");
        evt.AddOnIds.Should().Equal("plus");
        evt.HasConnectivity.Should().BeTrue();
        evt.HasBasePlan.Should().BeTrue();
        (evt.PeriodStart, evt.PeriodEnd).Should().Be((Jan, Feb));
    }

    [Fact]
    public void A_subscription_with_the_period_on_the_subscription_object_is_read_too()
    {
        var body = SubscriptionLegacyPeriod("evt_l", "cus_1", "sub_1", Now, Jan, Feb);

        var evt = Verify(Provider(), body, Sign(body, Now));

        (evt.PeriodStart, evt.PeriodEnd).Should().Be((Jan, Feb));
    }

    [Fact]
    public void A_deleted_subscription_carries_when_it_ended()
    {
        var body = SubscriptionUpdated("evt_d", "cus_1", "sub_1", "canceled", Now, Jan, Feb, "customer.subscription.deleted", endedAt: Now, prices: ["price_base"]);

        var evt = Verify(Provider(), body, Sign(body, Now));

        evt.Kind.Should().Be(BillingEventKind.SubscriptionDeleted);
        evt.EndedAt.Should().Be(Now);
    }

    [Fact]
    public void A_legacy_shaped_invoice_is_read_and_proration_lines_are_not_counted_as_paid_time()
    {
        var body = InvoicePaidLegacy("evt_i", "cus_1", "sub_1", Now, Jan, Feb);

        var evt = Verify(Provider(), body, Sign(body, Now));

        evt.SubscriptionId.Should().Be("sub_1");
        (evt.PeriodStart, evt.PeriodEnd).Should().Be((Jan, Feb));
    }

    [Fact]
    public void A_failed_payment_is_its_own_kind()
    {
        var body = InvoicePaid("evt_f", "cus_1", "sub_1", Now, Jan, Feb, "invoice.payment_failed");

        Verify(Provider(), body, Sign(body, Now)).Kind.Should().Be(BillingEventKind.InvoicePaymentFailed);
    }

    // ── wiring ───────────────────────────────────────────────────────────────

    private static ServiceCollection Wired(params (string Key, string? Value)[] values)
    {
        var settings = new Dictionary<string, string?>
        {
            ["TenantProtection:Directory"] = "true",
            ["TenantProtection:DirectoryKey"] = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray()),
            ["ConnectionStrings:directory"] = "Host=localhost;Database=dir_wiring",
            ["ConnectionStrings:flowledger"] = "Host=localhost;Database=ledger_wiring",
        };
        foreach (var (key, value) in values)
        {
            settings[key] = value;
        }

        var services = new ServiceCollection();
        services.AddTenantDirectory(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services;
    }

    [Fact]
    public void Billing_Disabled_registers_no_store_provider_or_Stripe_client()
    {
        var services = Wired();

        services.Should().NotContain(d => d.ServiceType == typeof(IBillingProvider) || d.ServiceType == typeof(IBillingStore) || d.ServiceType == typeof(ILicenceStore));
    }

    [Fact]
    public void Billing_Enabled_with_the_directory_registers_the_directory_store_and_the_Stripe_adapter()
    {
        var services = Wired(("Billing:Mode", "Enabled"));

        services.Single(d => d.ServiceType == typeof(IBillingStore)).Should().NotBeNull();
        services.Should().Contain(d => d.ServiceType == typeof(IBillingProvider)).And.Contain(d => d.ServiceType == typeof(ILicenceStore));
    }
}
