using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>ADR 0024 B2: Enabled billing needs a complete Stripe configuration; the catalogue maps configured Price ids both ways; the stored licence feeds the B1 evaluator.</summary>
public sealed class BillingStripeConfigTests
{
    [Fact]
    public void Disabled_billing_needs_no_Stripe_configuration()
    {
        BillingOptionsValidator.Validate(new BillingOptions { Stripe = new() }).Should().BeEmpty();
    }

    [Fact]
    public void Enabled_without_any_Stripe_configuration_reports_every_missing_setting()
    {
        var o = Enabled();
        o.Stripe = new();
        o.BasePlan.PriceId = null;
        o.AddOns.ForEach(a => a.PriceId = null);
        o.Connectivity.PriceId = null;

        var errors = BillingOptionsValidator.Validate(o);

        errors.Should().Contain(e => e.Contains("Billing:Stripe:SecretKey"))
            .And.Contain(e => e.Contains("Billing:Stripe:WebhookSecret"))
            .And.Contain(e => e.Contains("Billing:Stripe:SuccessUrl"))
            .And.Contain(e => e.Contains("Billing:Stripe:CancelUrl"))
            .And.Contain(e => e.Contains("Billing:Stripe:PortalReturnUrl"))
            .And.Contain(e => e.Contains("Billing:BasePlan:PriceId"))
            .And.Contain(e => e.Contains("Billing:AddOns:0:PriceId"))
            .And.Contain(e => e.Contains("Billing:Connectivity:PriceId"));
    }

    [Fact]
    public void Connectivity_needs_no_Price_when_it_is_included_in_the_base_plan()
    {
        BillingOptionsValidator.Validate(Enabled(connectivityIncluded: true)).Should().BeEmpty();
    }

    [Fact]
    public void Validation_messages_never_echo_a_secret_value()
    {
        var o = Enabled();
        o.Stripe.SuccessUrl = "not a url";
        var errors = string.Join(' ', BillingOptionsValidator.Validate(o));

        errors.Should().NotContain(o.Stripe.SecretKey!).And.NotContain(o.Stripe.WebhookSecret!);
    }

    [Theory]
    [InlineData("ftp://example.test/ok")]
    [InlineData("/relative")]
    [InlineData("")]
    public void Redirect_targets_must_be_absolute_http_urls(string url)
    {
        var o = Enabled();
        o.Stripe.CancelUrl = url;

        BillingOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("Billing:Stripe:CancelUrl");
    }

    [Fact]
    public void A_price_id_cannot_be_reused_across_plan_add_on_or_connectivity()
    {
        var o = Enabled();
        o.AddOns[1].PriceId = o.AddOns[0].PriceId;
        o.Connectivity.PriceId = o.BasePlan.PriceId;

        BillingOptionsValidator.Validate(o).Should().HaveCount(2).And.OnlyContain(e => e.Contains("PriceId") && e.Contains("repeats"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public void The_webhook_tolerance_is_bounded(int seconds)
    {
        var o = Enabled();
        o.Stripe.WebhookToleranceSeconds = seconds;

        BillingOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("WebhookToleranceSeconds");
    }

    [Fact]
    public void Options_do_not_reveal_secrets_when_printed()
    {
        var o = Enabled();

        o.Stripe.ToString().Should().NotContain(o.Stripe.SecretKey!).And.NotContain(o.Stripe.WebhookSecret!);
    }

    // ── catalogue ────────────────────────────────────────────────────────────

    [Fact]
    public void Checkout_lines_come_from_configured_price_ids()
    {
        var lines = new BillingCatalogue(Enabled()).BuildCheckout(["pro", "PRO", "plus"], includeConnectivity: true);

        lines.Select(l => l.PriceId).Should().Equal("price_test_base", "price_test_pro", "price_test_plus", "price_test_connectivity");
        lines.Should().OnlyContain(l => l.Quantity == 1);
    }

    [Fact]
    public void Connectivity_is_not_a_line_when_included_in_the_base_plan_or_declined()
    {
        new BillingCatalogue(Enabled(connectivityIncluded: true)).BuildCheckout(null, includeConnectivity: true).Should().ContainSingle();
        new BillingCatalogue(Enabled()).BuildCheckout(null, includeConnectivity: false).Should().ContainSingle();
    }

    [Fact]
    public void An_unknown_add_on_is_refused()
    {
        var act = () => new BillingCatalogue(Enabled()).BuildCheckout(["platinum"], includeConnectivity: false);

        act.Should().Throw<ArgumentException>().WithMessage("*platinum*");
    }

    [Fact]
    public void Classify_maps_price_ids_to_what_they_grant_and_ignores_foreign_prices()
    {
        var c = new BillingCatalogue(Enabled()).Classify(["price_test_base", "price_test_max", "price_test_connectivity", "price_someone_elses"]);

        c.HasBasePlan.Should().BeTrue();
        c.AddOnIds.Should().Equal("max");
        c.HasConnectivity.Should().BeTrue();
    }

    // ── durable licence provider feeds the B1 evaluator ──────────────────────

    private sealed class FakeLicenceStore(Dictionary<Guid, LicenceRecord> byTenant) : ILicenceStore
    {
        public LicenceRecord? Load(Guid tenant) => byTenant.GetValueOrDefault(tenant);
    }

    private static readonly FeatureKey Base = FeatureKey.From("demo.base");
    private static readonly FeatureKey Next = FeatureKey.From("demo.next");

    private static readonly IReadOnlyList<FeatureDefinition> Catalogue =
    [
        new(Base, T2025_1, FeatureAccess.BasePlan),
        new(Next, T2026_2, FeatureAccess.BasePlan),
    ];

    private static EntitlementService Gate(LicenceRecord? licence, DateTimeOffset now)
    {
        var tenant = Guid.NewGuid();
        var store = new FakeLicenceStore(licence is null ? [] : new() { [tenant] = licence });
        return new EntitlementService(Enabled(), new StoredLicenceProvider(store, () => tenant), TestClock.At(now), Catalogue);
    }

    [Fact]
    public void A_tenant_with_no_stored_licence_gets_only_free_features()
    {
        Gate(null, D(2026, 3, 1)).Allows(Base, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void No_current_tenant_means_no_licence()
    {
        var gate = new EntitlementService(Enabled(), new StoredLicenceProvider(new FakeLicenceStore([]), () => null), TestClock.At(D(2026, 3, 1)), Catalogue);

        gate.Allows(Base, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void Lapse_keeps_the_covered_train_and_resubscribing_reopens_newer_trains()
    {
        // Paid Jan 2025 to Jan 2026 (12 months, baseline 2025.1 + 1 train = 2025.2), lapsed, then resubscribed in Nov 2026.
        var first = P(D(2025, 1, 1), D(2026, 1, 1));
        var lapsedOnly = Licence([first]);
        var resubscribed = Licence([first, P(D(2026, 11, 1), D(2026, 12, 1))]);

        Gate(lapsedOnly, D(2026, 6, 1)).Allows(Base, T2026_2).Should().BeTrue("the covered train still includes an older feature");
        Gate(lapsedOnly, D(2026, 6, 1)).Allows(Next, T2026_2).Should().BeFalse("a lapsed licence does not unlock features from a later train");
        Gate(resubscribed, D(2026, 11, 15)).Allows(Next, T2026_2).Should().BeTrue("an active licence allows every train again");
        Gate(resubscribed, D(2027, 3, 1)).Allows(Next, T2026_2).Should().BeFalse("13 paid months in total still earn one train, so a second lapse falls back to 2025.2");
    }

    [Fact]
    public void Connectivity_is_taken_from_the_stored_record_and_never_outlives_an_active_period()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 2, 1))], connectivity: true);

        Gate(licence, D(2026, 1, 15)).AllowsProviderSync().Should().BeTrue();
        Gate(licence, D(2026, 3, 1)).AllowsProviderSync().Should().BeFalse("sync pauses once the paid period ends; data stays");
    }
}
