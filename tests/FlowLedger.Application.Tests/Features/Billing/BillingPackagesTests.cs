using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>
/// #309 owner pricing as configuration: tax as a separate add-on, standalone connectivity, a premium package that replaces the base plan and a
/// business package that extends it. Every reading is a config choice, so these tests drive the rules from options, not from code constants.
/// </summary>
public sealed class BillingPackagesTests
{
    private static readonly string[] BaseGroups = ["core.dashboard", "core.money", "core.plan", "core.analyze", "core.organize", "integrations.base"];

    /// <summary>The shipped defaults (appsettings.json) with Price ids filled in, on the test release calendar.</summary>
    private static BillingOptions Shipped()
    {
        var o = Enabled(connectivityIncluded: true);
        o.BasePlan.Features = [.. BaseGroups];
        o.AddOns =
        [
            new() { Id = "tax", Name = "Tax", MonthlyPrice = 5m, PriceId = "price_test_tax", Features = ["tax.estimator"] },
        ];
        o.Connectivity = new() { MonthlyMinimum = 5m, Included = true, Standalone = true, PriceId = "price_test_connectivity" };
        o.Packages =
        [
            new()
            {
                Id = "business", Name = "Business", MonthlyPrice = 10m, PriceId = "price_test_business", Standalone = false,
                Features = ["business.accounts"], IncludesAddOns = ["tax"],
            },
            new()
            {
                Id = "premium", Name = "Base Premium", MonthlyPrice = 8m, PriceId = "price_test_premium", Standalone = true,
                IncludesConnectivity = true, Features = [.. BaseGroups], IncludesAddOns = ["tax"],
            },
        ];
        return o;
    }

    private static LicenceRecord Paid(bool basePlan, bool connectivity = false, string[]? addOns = null, string[]? packages = null) =>
        new([P(D(2026, 1, 1), D(2027, 1, 1))], addOns ?? [], connectivity, basePlan, packages);

    private sealed class FixedLicence(LicenceRecord? licence) : ILicenceProvider
    {
        public LicenceRecord? Current() => licence;
    }

    private static EntitlementService Gate(BillingOptions o, LicenceRecord? licence) =>
        new(o, new FixedLicence(licence), TestClock.At(D(2026, 11, 1)));

    private static readonly ReleaseTrain App = T2026_2;

    // ── Billing:Mode=Disabled invariance ─────────────────────────────────────

    [Fact]
    public void Disabled_billing_is_unchanged_whatever_packages_and_grants_are_configured()
    {
        var o = Shipped();
        o.Mode = BillingMode.Disabled;
        var svc = Gate(o, null);

        svc.Enabled.Should().BeFalse();
        foreach (var key in FeatureCatalogue.All.Select(f => f.Key).Append(FeatureKey.From("never.heard.of.it")))
        {
            svc.Allows(key, T2025_1).Should().BeTrue($"{key} must stay on with billing disabled");
        }

        svc.AllowsProviderSync().Should().BeTrue();
        new OpenProviderSyncGate().Allows(Guid.NewGuid()).Should().BeTrue();
        BillingOptionsValidator.Validate(new BillingOptions()).Should().BeEmpty("a default install has no Billing section to validate");
    }

    // ── checkout lines ───────────────────────────────────────────────────────

    private static string[] Lines(BillingOptions o, string[]? addOns = null, bool connectivity = true, string[]? packages = null, bool basePlan = true) =>
        [.. new BillingCatalogue(o).BuildCheckout(addOns, connectivity, packages, basePlan).Select(l => l.PriceId)];

    [Fact]
    public void The_plain_base_checkout_is_what_it_always_was()
    {
        Lines(Shipped()).Should().Equal("price_test_base");
        Lines(Enabled()).Should().Equal("price_test_base", "price_test_connectivity");
    }

    [Fact]
    public void Tax_is_a_separate_add_on_that_can_be_bought_alone_or_on_the_base_plan()
    {
        Lines(Shipped(), ["tax"], connectivity: false, basePlan: false).Should().Equal("price_test_tax");
        Lines(Shipped(), ["tax"]).Should().Equal("price_test_base", "price_test_tax");
    }

    [Fact]
    public void Connectivity_can_be_bought_without_the_base_plan_when_it_is_standalone()
    {
        Lines(Shipped(), connectivity: true, basePlan: false).Should().Equal("price_test_connectivity");
    }

    [Fact]
    public void Connectivity_that_is_not_standalone_cannot_be_the_whole_subscription()
    {
        var o = Shipped();
        o.Connectivity.Standalone = false;

        new BillingCatalogue(o).TryBuildCheckout(null, true, out _, out var error, null, includeBasePlan: false).Should().BeFalse();
        error.Should().Contain("not sold on its own");
    }

    [Fact]
    public void A_standalone_package_replaces_the_base_plan_and_includes_connectivity_and_its_add_ons()
    {
        Lines(Shipped(), ["tax"], packages: ["premium"]).Should().Equal("price_test_premium");
    }

    [Fact]
    public void A_package_that_extends_the_base_plan_brings_the_base_line_even_when_it_was_declined()
    {
        Lines(Shipped(), packages: ["business"], basePlan: false).Should().Equal("price_test_base", "price_test_business");
    }

    [Fact]
    public void Connectivity_is_billed_with_a_package_only_when_nothing_includes_it()
    {
        var o = Shipped();
        o.Connectivity.Included = false;   // the base plan no longer carries connectivity; business does not either

        Lines(o, packages: ["business"]).Should().Equal("price_test_base", "price_test_business", "price_test_connectivity");
        Lines(o, packages: ["premium"]).Should().Equal("price_test_premium");   // premium includes connectivity
    }

    [Fact]
    public void An_empty_selection_and_unknown_ids_are_refused()
    {
        var c = new BillingCatalogue(Shipped());

        c.TryBuildCheckout(null, false, out _, out var empty, null, includeBasePlan: false).Should().BeFalse();
        empty.Should().Contain("at least one");
        c.TryBuildCheckout(null, false, out _, out var unknown, ["platinum"]).Should().BeFalse();
        unknown.Should().Contain("platinum");
    }

    [Fact]
    public void Classify_recognises_package_prices()
    {
        var c = new BillingCatalogue(Shipped()).Classify(["price_test_premium", "price_test_tax", "price_other"]);

        c.PackageIds.Should().Equal("premium");
        c.AddOnIds.Should().Equal("tax");
        c.HasBasePlan.Should().BeFalse();
    }

    // ── entitlement ──────────────────────────────────────────────────────────

    [Fact]
    public void Tax_is_not_part_of_the_base_plan()
    {
        Gate(Shipped(), Paid(basePlan: true)).Allows(FeatureCatalogue.TaxEstimator, App).Should().BeFalse();
        Gate(Shipped(), Paid(basePlan: true, addOns: ["tax"])).Allows(FeatureCatalogue.TaxEstimator, App).Should().BeTrue();
    }

    [Fact]
    public void Tax_alone_grants_tax_but_no_base_feature_and_no_sync()
    {
        var svc = Gate(Shipped(), Paid(basePlan: false, addOns: ["tax"]));

        svc.Allows(FeatureCatalogue.TaxEstimator, App).Should().BeTrue();
        svc.Allows(FeatureKey.From("core.dashboard"), App).Should().BeFalse();
        svc.AllowsProviderSync().Should().BeFalse();
    }

    [Fact]
    public void A_connectivity_only_subscriber_can_sync_but_holds_no_base_feature()
    {
        var svc = Gate(Shipped(), Paid(basePlan: false, connectivity: true));

        svc.AllowsProviderSync().Should().BeTrue("paid time exists and the connectivity line is billing");
        svc.Allows(FeatureKey.From("core.dashboard"), App).Should().BeFalse();
        svc.Allows(FeatureCatalogue.TaxEstimator, App).Should().BeFalse();
    }

    [Fact]
    public void Base_plan_that_includes_connectivity_syncs_without_a_separate_line()
    {
        var svc = Gate(Shipped(), Paid(basePlan: true));

        svc.AllowsProviderSync().Should().BeTrue();
        svc.Allows(FeatureKey.From("core.money"), App).Should().BeTrue();
    }

    [Fact]
    public void Premium_replaces_the_base_plan_and_brings_base_features_connectivity_and_tax()
    {
        var svc = Gate(Shipped(), Paid(basePlan: false, packages: ["premium"]));

        svc.Allows(FeatureKey.From("core.analyze"), App).Should().BeTrue();
        svc.Allows(FeatureCatalogue.TaxEstimator, App).Should().BeTrue("the premium package includes the tax add-on");
        svc.Allows(FeatureCatalogue.BusinessAccounts, App).Should().BeFalse();
        svc.AllowsProviderSync().Should().BeTrue();
    }

    [Fact]
    public void Business_extends_the_base_plan_and_includes_tax_and_business_accounts()
    {
        var svc = Gate(Shipped(), Paid(basePlan: true, packages: ["business"]));

        svc.Allows(FeatureCatalogue.BusinessAccounts, App).Should().BeTrue();
        svc.Allows(FeatureCatalogue.TaxEstimator, App).Should().BeTrue();
        svc.Allows(FeatureKey.From("core.dashboard"), App).Should().BeTrue();
    }

    [Fact]
    public void A_lapsed_licence_keeps_the_package_and_included_add_on_features_it_covers()
    {
        var lapsed = new LicenceRecord([P(D(2025, 1, 1), D(2026, 1, 1))], [], false, false, ["premium"]);
        var svc = Gate(Shipped(), lapsed);

        svc.Allows(FeatureCatalogue.TaxEstimator, T2025_1).Should().BeFalse("tax was introduced in 2026.1, after what the paid year covers");
        svc.AllowsProviderSync().Should().BeFalse("connectivity needs an active licence");
    }

    [Fact]
    public void A_lapsed_licence_keeps_the_tax_add_on_it_paid_for_but_not_one_it_never_bought()
    {
        // #309 owner decision 6: two paid years (2025.1 covers +2 trains = 2026.1), then lapsed on 2027-01-01; "now" is after the lapse.
        var clock = TestClock.At(D(2027, 3, 1));
        var period = P(D(2025, 1, 1), D(2027, 1, 1));

        var withTax = new EntitlementService(Shipped(), new FixedLicence(new LicenceRecord([period], ["tax"], false, true)), clock);
        var withoutTax = new EntitlementService(Shipped(), new FixedLicence(new LicenceRecord([period], [], false, true)), clock);

        withTax.Allows(FeatureCatalogue.TaxEstimator, T2026_1).Should().BeTrue("a lapsed licence keeps its add-ons of the covered train");
        withoutTax.Allows(FeatureCatalogue.TaxEstimator, T2026_1).Should().BeFalse("a lapsed licence does not gain an add-on it never bought");
    }

    [Fact]
    public void A_package_that_is_no_longer_configured_grants_nothing()
    {
        Gate(Shipped(), Paid(basePlan: false, packages: ["retired"])).Allows(FeatureCatalogue.BusinessAccounts, App).Should().BeFalse();
    }

    // ── status ───────────────────────────────────────────────────────────────

    private static SubscriptionStatus Status(BillingOptions o, LicenceRecord? licence)
    {
        var clock = TestClock.At(D(2026, 11, 1));
        var provider = new FixedLicence(licence);
        return new SubscriptionStatusService(o, provider, new EntitlementService(o, provider, clock), clock).Current();
    }

    [Fact]
    public void Status_lists_packages_and_marks_the_held_ones()
    {
        var status = Status(Shipped(), Paid(basePlan: false, packages: ["premium"]));

        status.Packages.Select(p => (p.Id, p.Held, p.Standalone)).Should().Equal(("business", false, false), ("premium", true, true));
        status.Plan.Held.Should().BeFalse("premium replaces the base plan");
        status.Connectivity.Should().Match<ConnectivityStatus>(c => c.Paid && c.SyncAllowed && c.Standalone);
        status.AddOns.Single(a => a.Id == "tax").Held.Should().BeTrue("included by premium");
        status.Features.Single(f => f.Key == "tax.estimator").Should().Match<FeatureStatus>(f => f.Allowed && f.Access == "addOn" && f.AddOnId == "tax");
    }

    [Fact]
    public void Status_for_a_connectivity_only_subscriber_says_what_is_missing()
    {
        var status = Status(Shipped(), Paid(basePlan: false, connectivity: true));

        status.Plan.Held.Should().BeFalse();
        status.Connectivity.Paid.Should().BeTrue();
        status.Features.Single(f => f.Key == "core.dashboard").Allowed.Should().BeFalse();
    }

    // ── validation ───────────────────────────────────────────────────────────

    [Fact]
    public void The_shipped_shape_validates()
    {
        BillingOptionsValidator.Validate(Shipped()).Should().BeEmpty();
    }

    [Fact]
    public void A_standalone_connectivity_sku_needs_a_Price_even_when_the_base_plan_includes_connectivity()
    {
        var o = Shipped();
        o.Connectivity.PriceId = null;

        BillingOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("Billing:Connectivity:PriceId");

        o.Connectivity.Standalone = false;
        BillingOptionsValidator.Validate(o).Should().BeEmpty();
    }

    [Fact]
    public void Packages_need_ids_prices_known_features_known_add_ons_and_unique_price_ids()
    {
        var o = Shipped();
        o.Packages[0].Id = " ";
        o.Packages[0].PriceId = null;
        o.Packages[1].Id = "business";
        o.Packages[1].PriceId = "price_test_tax";
        o.Packages[1].Features = ["no.such.feature"];
        o.Packages[1].IncludesAddOns = ["nope"];
        o.Packages[1].MonthlyPrice = -1m;

        var errors = BillingOptionsValidator.Validate(o);

        errors.Should().Contain(e => e.Contains("Billing:Packages:0:Id is required"));
        errors.Should().Contain(e => e.Contains("Billing:Packages:0:PriceId is required"));
        errors.Should().Contain(e => e.Contains("Billing:Packages:1:PriceId repeats"));
        errors.Should().Contain(e => e.Contains("Billing:Packages:1:Features") && e.Contains("no.such.feature"));
        errors.Should().Contain(e => e.Contains("Billing:Packages:1:IncludesAddOns") && e.Contains("nope"));
        errors.Should().Contain(e => e.Contains("Billing:Packages:1:MonthlyPrice must not be negative"));
    }

    [Fact]
    public void A_duplicate_package_id_is_refused_and_plan_features_must_be_in_the_catalogue()
    {
        var o = Shipped();
        o.Packages[1].Id = "BUSINESS";
        o.BasePlan.Features = ["core.dashboard", "made.up"];
        o.AddOns[0].Features = ["also.made.up"];

        var errors = BillingOptionsValidator.Validate(o);

        errors.Should().Contain(e => e.Contains("lists 'BUSINESS' twice"));
        errors.Should().Contain(e => e.Contains("Billing:BasePlan:Features") && e.Contains("made.up"));
        errors.Should().Contain(e => e.Contains("Billing:AddOns:0:Features") && e.Contains("also.made.up"));
    }

    // ── margin ───────────────────────────────────────────────────────────────

    [Fact]
    public void Margin_counts_package_subscribers_and_connectivity_only_subscribers()
    {
        var o = Shipped();

        // 4 base payers (connectivity included, so no extra), 2 premium, 1 business, 3 connectivity-only at $5.
        var revenue = MarginCalculator.Revenue(
            o, payingUsers: 4, connectivityUsers: 4, packageSubscribers: new Dictionary<string, int> { ["premium"] = 2, ["business"] = 1 }, connectivityOnlyUsers: 3);

        revenue.Should().Be((4 * 5m) + (2 * 8m) + (1 * 10m) + (3 * 5m));
    }

    [Fact]
    public void Margin_is_unchanged_when_no_package_or_connectivity_only_data_is_given()
    {
        var o = Enabled();

        MarginCalculator.Revenue(o, 3, 3).Should().Be((3 * 5m) + (3 * 5m));
    }
}
