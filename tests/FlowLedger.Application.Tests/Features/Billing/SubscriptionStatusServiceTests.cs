using System.Text.Json;
using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>ADR 0024 B4: the status the subscription page renders, for each licence scenario, built from the same evaluator the gates use.</summary>
public sealed class SubscriptionStatusServiceTests
{
    private sealed class FixedLicence(LicenceRecord? licence) : ILicenceProvider
    {
        public LicenceRecord? Current() => licence;
    }

    private static SubscriptionStatus Status(DateTimeOffset now, LicenceRecord? licence, BillingOptions? options = null)
    {
        var o = options ?? Enabled();
        if (options is null)
        {
            o.BasePlan.Features = ["tax.estimator"];   // these scenarios read the base-plan path; the shipped config sells tax as an add-on
        }

        var clock = TestClock.At(now);
        var provider = new FixedLicence(licence);
        return new SubscriptionStatusService(o, provider, new EntitlementService(o, provider, clock), clock).Current();
    }

    [Fact]
    public void A_tenant_that_never_subscribed_has_only_free_features_and_no_dates()
    {
        var status = Status(D(2026, 3, 1), null);

        status.State.Should().Be("never");
        status.PaidThrough.Should().BeNull();
        status.CoveredTrain.Should().BeNull();
        status.AppReleaseTrain.Should().Be("2026.2");
        status.Plan.Held.Should().BeFalse();
        status.Lapse.Lapsed.Should().BeFalse();
        status.Connectivity.SyncAllowed.Should().BeFalse();
        status.Connectivity.Reason.Should().Contain("needs a subscription");
        status.Features.Single(f => f.Key == "tax.estimator").Should().Match<FeatureStatus>(
            f => f.Key == "tax.estimator" && !f.Allowed && f.Reason == "Needs a subscription." && f.IntroducedInTrain == "2026.1");
        status.AddOns.Select(a => a.Held).Should().AllBeEquivalentTo(false);
    }

    [Fact]
    public void An_active_tenant_is_covered_up_to_the_app_train_and_paid_through_the_end_of_the_unbroken_run()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 2, 1)), P(D(2026, 2, 1), D(2026, 4, 1))], connectivity: true, "plus");

        var status = Status(D(2026, 3, 1), licence);

        status.State.Should().Be("active");
        status.PaidThrough.Should().Be(D(2026, 4, 1));
        status.CoveredTrain.Should().Be("2026.2");
        status.Plan.Held.Should().BeTrue();
        status.Features.Single(f => f.Key == "tax.estimator").Allowed.Should().BeTrue();
        status.Features.Single(f => f.Key == "tax.estimator").Reason.Should().BeNull();
        status.Connectivity.Should().Match<ConnectivityStatus>(c => c.Paid && c.SyncAllowed && c.Reason == null);
        status.AddOns.Single(a => a.Id == "plus").Held.Should().BeTrue();
        status.AddOns.Single(a => a.Id == "pro").Held.Should().BeFalse();
        status.CoverageNote.Should().Contain("active").And.Contain("2026.2");
        status.Lapse.Lapsed.Should().BeFalse();
    }

    [Fact]
    public void A_lapsed_tenant_keeps_the_fallback_train_and_is_denied_newer_features()
    {
        // 12 paid months from 2025.1: covers 2025.2 only; tax.estimator shipped in 2026.1.
        var licence = Licence([P(D(2025, 1, 1), D(2026, 1, 1))], connectivity: true, "pro");

        var status = Status(D(2026, 6, 1), licence);

        status.State.Should().Be("lapsed");
        status.Lapse.Should().Match<LapseStatus>(l => l.Lapsed && l.LapsedOn == D(2026, 1, 1));
        status.PaidThrough.Should().Be(D(2026, 1, 1));
        status.CoveredTrain.Should().Be("2025.2");
        status.CoverageNote.Should().Be("Your licence covers features up to release 2025.2; newer releases need an active subscription.");
        status.Features.Single(f => f.Key == "tax.estimator").Allowed.Should().BeFalse();
        status.Features.Single(f => f.Key == "tax.estimator").Reason.Should().Contain("2026.1").And.Contain("newer than your lapsed licence covers");
        status.Connectivity.SyncAllowed.Should().BeFalse("connectivity is never part of the fallback licence");
        status.Connectivity.Reason.Should().Contain("paused");
        status.AddOns.Single(a => a.Id == "pro").Held.Should().BeTrue("a lapsed licence keeps the add-ons it had");
        status.Lapse.DataNote.Should().Contain("export is always available");
    }

    [Fact]
    public void A_lapsed_tenant_whose_history_covers_the_feature_train_still_has_the_feature()
    {
        // A run from 2025-10-01 (train 2025.2 in effect) of 12 months earns one train: 2026.1, which is the newest released before it ended.
        var licence = Licence([P(D(2025, 10, 1), D(2026, 10, 1))]);

        var status = Status(D(2026, 11, 1), licence);

        status.State.Should().Be("lapsed");
        status.CoveredTrain.Should().Be("2026.1");
        status.Features.Single(f => f.Key == "tax.estimator").Allowed.Should().BeTrue();
    }

    [Fact]
    public void A_short_lapsed_run_covers_the_train_in_effect_when_it_began()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 1, 15))]);

        var status = Status(D(2026, 3, 1), licence);

        status.State.Should().Be("lapsed");
        status.CoveredTrain.Should().Be("2026.1", "the baseline is the train in effect when the run began");
        status.Lapse.LapsedOn.Should().Be(D(2026, 1, 15));
    }

    [Fact]
    public void A_connectivity_only_lapse_keeps_the_plan_active_but_pauses_sync_with_an_add_connectivity_reason()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: false);

        var status = Status(D(2026, 3, 1), licence);

        status.State.Should().Be("active");
        status.Features.Single(f => f.Key == "tax.estimator").Allowed.Should().BeTrue();
        status.Connectivity.Included.Should().BeFalse();
        status.Connectivity.Paid.Should().BeFalse();
        status.Connectivity.SyncAllowed.Should().BeFalse();
        status.Connectivity.Reason.Should().Contain("Add connectivity");
        status.Lapse.Lapsed.Should().BeFalse();
    }

    [Fact]
    public void When_connectivity_is_included_in_the_base_plan_an_active_tenant_can_sync_without_the_separate_entitlement()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: false);

        var status = Status(D(2026, 3, 1), licence, Enabled(connectivityIncluded: true));

        status.Connectivity.Should().Match<ConnectivityStatus>(c => c.Included && c.Paid && c.SyncAllowed);
    }

    [Fact]
    public void The_serialised_status_carries_no_processor_identifier_price_id_or_secret()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: true, "plus");

        var json = JsonSerializer.Serialize(Status(D(2026, 3, 1), licence), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        json.Should().NotContain("price_").And.NotContain("sk_").And.NotContain("whsec_").And.NotContain("cus_").And.NotContain("sub_");
    }
}
