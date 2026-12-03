using FlowLedger.Application.Features.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using static FlowLedger.Application.Tests.Features.Billing.BillingTestData;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>ADR 0024 B3: the per-tenant sync gate, on/off matrix including a lapse in the middle of a month and a later resubscribe.</summary>
public sealed class ProviderSyncGateTests
{
    private sealed class Store(Dictionary<Guid, LicenceRecord?> licences) : ILicenceStore
    {
        public LicenceRecord? Load(Guid tenant) => licences.GetValueOrDefault(tenant);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly Guid Paying = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Stranger = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static EntitlementProviderSyncGate Gate(MutableClock clock, BillingOptions options, LicenceRecord? paying) =>
        new(options, new Store(new Dictionary<Guid, LicenceRecord?> { [Paying] = paying }), clock);

    [Fact]
    public void Disabled_billing_allows_every_tenant_even_one_with_no_licence()
    {
        var options = Enabled();
        options.Mode = BillingMode.Disabled;
        var gate = Gate(new MutableClock(D(2026, 3, 1)), options, null);

        gate.Enabled.Should().BeFalse();
        gate.Allows(Paying).Should().BeTrue();
        gate.Allows(Stranger).Should().BeTrue();
    }

    [Fact]
    public void The_open_gate_used_when_billing_is_off_never_pauses_anyone()
    {
        var gate = new OpenProviderSyncGate();

        gate.Enabled.Should().BeFalse();
        gate.Allows(Guid.NewGuid()).Should().BeTrue();
    }

    [Fact]
    public void Enabled_billing_denies_a_tenant_with_no_licence_and_an_unknown_tenant()
    {
        var gate = Gate(new MutableClock(D(2026, 3, 1)), Enabled(), null);

        gate.Enabled.Should().BeTrue();
        gate.Allows(Paying).Should().BeFalse();
        gate.Allows(Stranger).Should().BeFalse();
    }

    [Fact]
    public void A_paid_period_without_the_connectivity_entitlement_is_still_paused_when_connectivity_is_a_separate_line()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: false);

        Gate(new MutableClock(D(2026, 3, 1)), Enabled(connectivityIncluded: false), licence).Allows(Paying).Should().BeFalse();
        Gate(new MutableClock(D(2026, 3, 1)), Enabled(connectivityIncluded: false), licence with { ConnectivityPaid = true }).Allows(Paying).Should().BeTrue();
    }

    [Fact]
    public void With_connectivity_included_in_the_base_plan_an_active_licence_alone_is_enough()
    {
        var licence = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: false);

        Gate(new MutableClock(D(2026, 3, 1)), Enabled(connectivityIncluded: true), licence).Allows(Paying).Should().BeTrue();
    }

    [Fact]
    public void A_lapse_in_the_middle_of_a_month_pauses_from_that_instant_and_resubscribing_resumes()
    {
        var clock = new MutableClock(D(2026, 3, 1));
        // Paid Jan 1 .. Mar 15 (lapses mid-month), then resubscribes for Apr 10 .. May 10.
        var licence = Licence([P(D(2026, 1, 1), D(2026, 3, 15)), P(D(2026, 4, 10), D(2026, 5, 10))], connectivity: true);
        var gate = Gate(clock, Enabled(), licence);

        gate.Allows(Paying).Should().BeTrue("inside the first paid period");

        clock.Now = new DateTimeOffset(2026, 3, 14, 23, 59, 59, TimeSpan.Zero);
        gate.Allows(Paying).Should().BeTrue("the last second before the lapse");

        clock.Now = D(2026, 3, 15);
        gate.Allows(Paying).Should().BeFalse("the period is half-open: paused the instant it ends");

        clock.Now = D(2026, 4, 9);
        gate.Allows(Paying).Should().BeFalse("still lapsed between the periods");

        clock.Now = D(2026, 4, 10);
        gate.Allows(Paying).Should().BeTrue("resubscribed: sync resumes the moment the new period starts");

        clock.Now = D(2026, 5, 10);
        gate.Allows(Paying).Should().BeFalse();
    }

    [Fact]
    public void The_gate_decides_per_tenant_not_per_request_context()
    {
        var clock = new MutableClock(D(2026, 3, 1));
        var gate = new EntitlementProviderSyncGate(
            Enabled(),
            new Store(new Dictionary<Guid, LicenceRecord?>
            {
                [Paying] = Licence([P(D(2026, 1, 1), D(2026, 12, 1))], connectivity: true),
                [Stranger] = null,
            }),
            clock);

        gate.Allows(Paying).Should().BeTrue();
        gate.Allows(Stranger).Should().BeFalse();
        gate.Allows(Paying).Should().BeTrue("asking about another tenant leaves no state behind");
    }

    [Fact]
    public void The_gate_never_consults_the_fallback_version_rule_for_connectivity()
    {
        // A lapsed licence still keeps old features (fallback version) but must NOT keep provider calls.
        var licence = Licence([P(D(2025, 1, 1), D(2026, 1, 1))], connectivity: true);

        Gate(new MutableClock(TestClock.Instant), Enabled(), licence).Allows(Paying).Should().BeFalse();
    }

    [Fact]
    public void The_pause_reason_is_the_documented_status_text()
    {
        ProviderSyncPause.Reason.Should().Be("paused: connectivity subscription inactive");
        new SyncPausedException().Message.Should().Be(ProviderSyncPause.Reason);
    }
}
