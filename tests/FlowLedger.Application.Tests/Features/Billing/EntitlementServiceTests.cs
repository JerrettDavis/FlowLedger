using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

public sealed class EntitlementServiceTests
{
    private static readonly FeatureKey Free = FeatureKey.From("demo.free");
    private static readonly FeatureKey Old = FeatureKey.From("demo.old");        // base plan, 2025.1
    private static readonly FeatureKey Mid = FeatureKey.From("demo.mid");        // base plan, 2025.2
    private static readonly FeatureKey New = FeatureKey.From("demo.new");        // base plan, 2026.2
    private static readonly FeatureKey Pro = FeatureKey.From("demo.pro");        // add-on "pro", 2025.1
    private static readonly FeatureKey Unknown = FeatureKey.From("demo.unknown");

    private static readonly IReadOnlyList<FeatureDefinition> Catalogue =
    [
        new(Free, T2025_1),
        new(Old, T2025_1),
        new(Mid, T2025_2),
        new(New, T2026_2),
        new(Pro, T2025_1),
    ];

    private sealed class FixedLicence(LicenceRecord? licence) : ILicenceProvider
    {
        public LicenceRecord? Current() => licence;
    }

    private static EntitlementService Service(DateTimeOffset now, LicenceRecord? licence, BillingOptions? options = null) =>
        new(options ?? EnabledWithDemoGrants(), new FixedLicence(licence), TestClock.At(now), Catalogue);

    private static LicenceRecord PaidYear2025() => Licence([P(D(2025, 1, 1), D(2026, 1, 1))]);

    // ── Billing:Mode=Disabled ────────────────────────────────────────────────

    [Fact]
    public void Disabled_billing_allows_everything_even_unknown_features_with_no_licence()
    {
        var options = EnabledWithDemoGrants();
        options.Mode = BillingMode.Disabled;
        var svc = Service(D(2026, 3, 1), null, options);

        svc.Enabled.Should().BeFalse();
        svc.Allows(Unknown, T2025_1).Should().BeTrue();
        svc.Allows(New, T2025_1).Should().BeTrue();
        svc.AllowsProviderSync().Should().BeTrue();
    }

    [Fact]
    public void A_default_constructed_options_object_is_Disabled()
    {
        new BillingOptions().Mode.Should().Be(BillingMode.Disabled);
    }

    // ── fail closed while Enabled ────────────────────────────────────────────

    [Fact]
    public void Enabled_with_no_licence_allows_nothing_and_a_feature_no_plan_lists_is_never_granted()
    {
        var svc = Service(D(2026, 3, 1), null);

        svc.Allows(Free, T2026_2).Should().BeFalse();
        Service(D(2025, 6, 1), PaidYear2025()).Allows(Free, T2026_2).Should().BeFalse("no plan, package or add-on lists it");
        svc.Allows(Old, T2026_2).Should().BeFalse();
        svc.Allows(Pro, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void An_unknown_feature_is_denied_while_EnabledWithDemoGrants()
    {
        Service(D(2025, 6, 1), PaidYear2025()).Allows(Unknown, T2026_2).Should().BeFalse();
    }

    // ── active licence ───────────────────────────────────────────────────────

    [Fact]
    public void An_active_licence_allows_base_plan_features_up_to_the_app_train()
    {
        var svc = Service(D(2025, 6, 1), PaidYear2025());

        svc.Allows(Old, T2026_2).Should().BeTrue();
        svc.Allows(New, T2026_2).Should().BeTrue();
    }

    [Fact]
    public void A_feature_introduced_after_the_apps_train_is_denied_even_when_active()
    {
        Service(D(2025, 6, 1), PaidYear2025()).Allows(New, T2026_1).Should().BeFalse();
    }

    [Fact]
    public void An_add_on_feature_needs_the_add_on()
    {
        var without = Service(D(2025, 6, 1), PaidYear2025());
        var with = Service(D(2025, 6, 1), Licence([P(D(2025, 1, 1), D(2026, 1, 1))], false, "PRO"));

        without.Allows(Pro, T2026_2).Should().BeFalse();
        with.Allows(Pro, T2026_2).Should().BeTrue("add-on ids compare case-insensitively");
    }

    // ── lapse, fallback and resubscribe ──────────────────────────────────────

    [Fact]
    public void A_lapsed_licence_keeps_the_features_of_its_highest_covered_train()
    {
        var svc = Service(D(2026, 3, 1), PaidYear2025());   // covers 2025.2

        svc.Allows(Old, T2026_2).Should().BeTrue();
        svc.Allows(Mid, T2026_2).Should().BeTrue();
        svc.Allows(New, T2026_2).Should().BeFalse("introduced in 2026.2, after the covered 2025.2");
    }

    [Fact]
    public void A_bugfix_release_of_a_covered_train_stays_allowed_whatever_newer_train_the_app_is_on()
    {
        // patch releases are not trains: an app on 2027.1 still runs covered 2025.x features for a lapsed licence
        Service(D(2026, 3, 1), PaidYear2025()).Allows(Old, T2027_1).Should().BeTrue();
    }

    [Fact]
    public void A_lapsed_licence_keeps_its_add_on_features_of_covered_trains()
    {
        var lapsed = Licence([P(D(2025, 1, 1), D(2026, 1, 1))], false, "pro");
        Service(D(2026, 3, 1), lapsed).Allows(Pro, T2026_2).Should().BeTrue();
    }

    [Fact]
    public void A_lapsed_licence_without_the_add_on_does_not_gain_it()
    {
        Service(D(2026, 3, 1), PaidYear2025()).Allows(Pro, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void Resubscribing_restores_newer_trains()
    {
        var resubscribed = Licence([P(D(2025, 1, 1), D(2026, 1, 1)), P(D(2026, 4, 1), D(2026, 5, 1))]);

        Service(D(2026, 3, 1), resubscribed).Allows(New, T2026_2).Should().BeFalse("still lapsed");
        Service(D(2026, 4, 15), resubscribed).Allows(New, T2026_2).Should().BeTrue("active again");
    }

    [Fact]
    public void The_lapse_boundary_is_the_period_end_instant()
    {
        var svc = Service(D(2026, 1, 1).AddTicks(-1), PaidYear2025());
        svc.Allows(New, T2026_2).Should().BeTrue("one tick before the end the licence is still active");

        Service(D(2026, 1, 1), PaidYear2025()).Allows(New, T2026_2).Should().BeFalse("at the end instant it has lapsed");
    }

    [Fact]
    public void A_lapsed_licence_that_never_earned_a_year_keeps_only_its_baseline_train()
    {
        var shortPaid = Licence([P(D(2025, 1, 1), D(2025, 4, 1))]);
        var svc = Service(D(2026, 3, 1), shortPaid);

        svc.Allows(Old, T2026_2).Should().BeTrue();
        svc.Allows(Mid, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void Accrual_mode_changes_the_outcome_for_runs_with_a_gap()
    {
        var gapped = Licence([P(D(2025, 1, 1), D(2025, 7, 1)), P(D(2025, 8, 1), D(2026, 2, 1))]);

        Service(D(2026, 6, 1), gapped, EnabledWithDemoGrants(LicenceAccrualMode.Monthly)).Allows(Mid, T2026_2).Should().BeTrue();
        Service(D(2026, 6, 1), gapped, EnabledWithDemoGrants(LicenceAccrualMode.ContinuousYear)).Allows(Mid, T2026_2).Should().BeFalse();
    }

    [Fact]
    public void A_licence_with_a_period_in_the_future_only_is_not_active_and_covers_nothing()
    {
        var future = Licence([P(D(2026, 6, 1), D(2027, 6, 1))]);
        var svc = Service(D(2026, 3, 1), future);

        svc.Allows(Old, T2026_2).Should().BeFalse();
        svc.Allows(Free, T2026_2).Should().BeFalse();
    }

    // ── provider connectivity ────────────────────────────────────────────────

    [Fact]
    public void Provider_sync_needs_the_separate_connectivity_entitlement_when_it_is_not_included()
    {
        var paid = D(2025, 6, 1);
        Service(paid, PaidYear2025()).AllowsProviderSync().Should().BeFalse();
        Service(paid, Licence([P(D(2025, 1, 1), D(2026, 1, 1))], true)).AllowsProviderSync().Should().BeTrue();
    }

    [Fact]
    public void Provider_sync_rides_on_the_base_plan_when_connectivity_is_included()
    {
        Service(D(2025, 6, 1), PaidYear2025(), EnabledWithDemoGrants(connectivityIncluded: true)).AllowsProviderSync().Should().BeTrue();
    }

    [Fact]
    public void Provider_sync_pauses_on_lapse_even_though_features_fall_back()
    {
        var lapsed = Licence([P(D(2025, 1, 1), D(2026, 1, 1))], true);
        var svc = Service(D(2026, 3, 1), lapsed, EnabledWithDemoGrants(connectivityIncluded: true));

        svc.AllowsProviderSync().Should().BeFalse();
        svc.Allows(Old, T2026_2).Should().BeTrue("the data and covered features stay");
    }

    [Fact]
    public void Provider_sync_is_denied_without_a_licence_while_EnabledWithDemoGrants()
    {
        Service(D(2026, 3, 1), null).AllowsProviderSync().Should().BeFalse();
    }

    [Fact]
    public void The_app_release_train_comes_from_configuration()
    {
        Service(D(2026, 3, 1), null).AppReleaseTrain.Should().Be(T2026_2);
    }

    [Fact]
    public void The_shipped_catalogue_has_valid_unique_keys_and_holds_only_code_facts()
    {
        FeatureCatalogue.All.Select(f => f.Key).Should().OnlyHaveUniqueItems();
        FeatureCatalogue.Find(FeatureCatalogue.TaxEstimator).Should().NotBeNull();
        FeatureCatalogue.Find(FeatureCatalogue.BusinessAccounts).Should().NotBeNull();
    }
}
