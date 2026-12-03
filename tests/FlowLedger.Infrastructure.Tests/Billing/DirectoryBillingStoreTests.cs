using System.Security.Cryptography;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static FlowLedger.Infrastructure.Tests.Billing.StripeFixtures;

namespace FlowLedger.Infrastructure.Tests.Billing;

/// <summary>
/// ADR 0024 B2 against a real Postgres: idempotent webhook application, customer-only tenant attribution, paid-period derivation, and the
/// stored licence feeding the B1 fallback-version evaluator across lapse and resubscribe.
/// </summary>
[Collection("Integration")]
public sealed class DirectoryBillingStoreTests(IntegrationTestFixture fixture)
{
    private static DateTimeOffset D(int y, int m, int d) => new(y, m, d, 0, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Harness(DirectoryDb Directory, DirectoryBillingStore Store, DirectoryTenantRefResolver Resolver, MutableClock Clock, HmacLedgerTenantIdDeriver Deriver)
    {
        public Guid AddTenant(bool legacy = true)
        {
            var tenantRef = Guid.NewGuid();
            var ledgerId = legacy ? Guid.NewGuid() : Deriver.Derive(tenantRef);
            using var db = Directory.Create();
            db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = legacy ? ledgerId : null, CreatedUtc = Clock.Now });
            db.SaveChanges();
            return ledgerId;
        }

        public EntitlementService Gate(Guid tenant, BillingOptions? options = null) =>
            new(options ?? Granting(), new StoredLicenceProvider(Store, () => tenant), Clock, Catalogue);
    }

    private static readonly FeatureKey BaseFeature = FeatureKey.From("demo.base");
    private static readonly FeatureKey NewFeature = FeatureKey.From("demo.new");
    private static readonly FeatureKey PlusFeature = FeatureKey.From("demo.plus");

    private static readonly IReadOnlyList<FeatureDefinition> Catalogue =
    [
        new(BaseFeature, new ReleaseTrain(2025, 1)),
        new(NewFeature, new ReleaseTrain(2026, 2)),
        new(PlusFeature, new ReleaseTrain(2025, 1)),
    ];

    /// <summary>The fixture options with the demo features granted: the base plan lists base/new, the plus add-on lists plus.</summary>
    private static BillingOptions Granting()
    {
        var o = Options();
        o.BasePlan.Features = ["demo.base", "demo.new"];
        o.AddOns[0].Features = ["demo.plus"];
        o.Packages[0].Features = ["demo.base"];
        return o;
    }

    private async Task<Harness> NewAsync(DateTimeOffset? now = null)
    {
        var name = "bill_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
        var directory = new DirectoryDb(cs);
        await using (var ctx = directory.Create())
        {
            await ctx.Database.MigrateAsync();
        }

        var clock = new MutableClock(now ?? Now);
        var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
        var resolver = new DirectoryTenantRefResolver(directory, deriver, clock);
        return new Harness(directory, new DirectoryBillingStore(directory, resolver, clock, NullLogger<DirectoryBillingStore>.Instance), resolver, clock, deriver);
    }

    private static async Task<string> MapCustomerAsync(Harness h, Guid tenant, string customer = "cus_1")
    {
        await h.Store.SaveCustomerAsync(tenant, customer, CancellationToken.None);
        return customer;
    }

    private static Task<BillingApplyOutcome> Apply(Harness h, BillingWebhookEvent evt) => h.Store.ApplyAsync(evt, CancellationToken.None);

    private static BillingWebhookEvent Paid(string id, string customer, string sub, DateTimeOffset start, DateTimeOffset end, DateTimeOffset? created = null) =>
        Event(id, BillingEventKind.InvoicePaid, customer, sub, created ?? start, start, end);

    private static async Task<int> CountAsync(Harness h, string table)
    {
        await using var db = h.Directory.Create();
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM directory.{table}", (NpgsqlConnection)db.Database.GetDbConnection());
        await db.Database.OpenConnectionAsync();
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    // ── customer mapping ─────────────────────────────────────────────────────

    [DockerFact]
    public async Task Customer_mapping_round_trips_and_the_first_customer_wins()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();

        (await h.Store.FindCustomerAsync(tenant, default)).Should().BeNull();
        (await h.Store.SaveCustomerAsync(tenant, "cus_first", default)).Should().Be("cus_first");
        (await h.Store.SaveCustomerAsync(tenant, "cus_second", default)).Should().Be("cus_first", "one customer per tenant; a racing second save returns the winner");
        (await h.Store.FindCustomerAsync(tenant, default)).Should().Be("cus_first");
    }

    [DockerFact]
    public async Task A_tenant_missing_from_the_directory_cannot_be_given_a_customer()
    {
        var h = await NewAsync();

        var act = () => h.Store.SaveCustomerAsync(Guid.NewGuid(), "cus_x", default);

        await act.Should().ThrowAsync<BillingTenantUnknownException>();
    }

    [DockerFact]
    public async Task Tenants_are_resolved_by_legacy_id_and_by_derived_ledger_id()
    {
        var h = await NewAsync();
        var legacy = h.AddTenant(legacy: true);
        var derived = h.AddTenant(legacy: false);

        h.Resolver.Resolve(legacy).Should().NotBeNull();
        h.Resolver.Resolve(derived).Should().NotBeNull("after the re-key the ledger id is the HMAC of the ref");
        (await h.Resolver.ResolveAsync(derived, default)).Should().Be(h.Resolver.Resolve(derived));
        h.Resolver.Resolve(Guid.NewGuid()).Should().BeNull();
    }

    // ── webhook application ──────────────────────────────────────────────────

    [DockerFact]
    public async Task An_event_for_an_unknown_customer_changes_nothing_and_is_not_logged_as_applied()
    {
        var h = await NewAsync();
        h.AddTenant();

        var outcome = await Apply(h, Paid("evt_1", "cus_stranger", "sub_x", D(2026, 1, 1), D(2026, 2, 1)));

        outcome.Should().Be(BillingApplyOutcome.UnknownCustomer);
        (await CountAsync(h, "licences")).Should().Be(0);
        (await CountAsync(h, "billing_events")).Should().Be(0, "the event id is not claimed, so a later redelivery after the customer is mapped still applies");
    }

    [DockerFact]
    public async Task The_same_event_delivered_twice_is_applied_once()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        var evt = Paid("evt_1", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1));

        (await Apply(h, evt)).Should().Be(BillingApplyOutcome.Applied);
        (await Apply(h, evt)).Should().Be(BillingApplyOutcome.Duplicate);
        (await Apply(h, evt)).Should().Be(BillingApplyOutcome.Duplicate);

        (await CountAsync(h, "licences")).Should().Be(1);
        (await CountAsync(h, "billing_events")).Should().Be(1);
    }

    [DockerFact]
    public async Task Concurrent_twin_deliveries_apply_exactly_once()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        var evt = Paid("evt_race", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Apply(h, evt)));

        outcomes.Count(o => o == BillingApplyOutcome.Applied).Should().Be(1);
        outcomes.Count(o => o == BillingApplyOutcome.Duplicate).Should().Be(5);
        (await CountAsync(h, "licences")).Should().Be(1);
    }

    [DockerFact]
    public async Task The_tenant_comes_only_from_the_customer_mapping_never_from_the_payload()
    {
        var h = await NewAsync();
        var a = h.AddTenant();
        var b = h.AddTenant();
        var customerA = await MapCustomerAsync(h, a, "cus_a");
        await MapCustomerAsync(h, b, "cus_b");

        // Tenant A pays, claiming sub_1; a later event for tenant B's customer names the same subscription id: it must not move or extend A's paid time.
        await Apply(h, Paid("evt_a", customerA, "sub_1", D(2026, 1, 1), D(2026, 2, 1)));
        var hijack = await Apply(h, Paid("evt_b", "cus_b", "sub_1", D(2026, 2, 1), D(2026, 3, 1)));
        await Apply(h, Event("evt_sub", BillingEventKind.SubscriptionChanged, customerA, "sub_1", D(2026, 1, 1), status: "active"));
        var hijackSub = await Apply(h, Event("evt_sub_b", BillingEventKind.SubscriptionChanged, "cus_b", "sub_1", D(2026, 1, 2), status: "active", addOns: ["plus"]));

        hijackSub.Should().Be(BillingApplyOutcome.Ignored);
        hijack.Should().Be(BillingApplyOutcome.Applied, "no subscription row existed yet, so the paid period is recorded against B's own customer, not A's");
        h.Store.Load(a)!.PaidPeriods.Should().ContainSingle().Which.Should().Be(new PaidPeriod(D(2026, 1, 1), D(2026, 2, 1)));
        h.Store.Load(a)!.AddOnIds.Should().BeEmpty();
    }

    [DockerFact]
    public async Task A_paid_invoice_records_a_period_and_a_retry_with_the_same_period_adds_nothing()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        await Apply(h, Paid("evt_1", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1)));

        var again = await Apply(h, Paid("evt_1_resent_under_new_id", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1)));

        again.Should().Be(BillingApplyOutcome.Ignored);
        (await CountAsync(h, "licences")).Should().Be(1);
    }

    // ── paid-period derivation feeding the B1 evaluator ──────────────────────

    [DockerFact]
    public async Task Lapse_keeps_the_covered_train_and_resubscribing_reopens_newer_ones()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);

        // Twelve paid months in 2025 (renewals as monthly invoices), then nothing: the licence lapses.
        for (var month = 1; month <= 12; month++)
        {
            await Apply(h, Paid($"evt_2025_{month}", customer, "sub_old", D(2025, month, 1), month == 12 ? D(2026, 1, 1) : D(2025, month + 1, 1)));
        }

        await Apply(h, Event("evt_old_deleted", BillingEventKind.SubscriptionDeleted, customer, "sub_old", D(2026, 1, 1), endedAt: D(2026, 1, 1)));

        h.Clock.Now = D(2026, 6, 1);
        var lapsed = h.Gate(tenant);
        lapsed.AllowsProviderSync().Should().BeFalse("connectivity needs an active period");
        lapsed.Allows(BaseFeature, new ReleaseTrain(2026, 2)).Should().BeTrue("a feature from a covered train is kept after a lapse");
        lapsed.Allows(NewFeature, new ReleaseTrain(2026, 2)).Should().BeFalse("a train shipped after the lapse is not covered");

        // Resubscribe (a new Stripe subscription) in November 2026.
        h.Clock.Now = D(2026, 11, 5);
        await Apply(h, Paid("evt_new_1", customer, "sub_new", D(2026, 11, 1), D(2026, 12, 1)));
        h.Gate(tenant).Allows(NewFeature, new ReleaseTrain(2026, 2)).Should().BeTrue("an active licence allows every train again");

        // The second subscription also lapses: 12 + 1 paid months is one train of credit, so the newer feature closes again.
        h.Clock.Now = D(2027, 3, 1);
        h.Gate(tenant).Allows(NewFeature, new ReleaseTrain(2026, 2)).Should().BeFalse();
        h.Gate(tenant).Allows(BaseFeature, new ReleaseTrain(2026, 2)).Should().BeTrue();
    }

    [DockerFact]
    public async Task An_active_subscription_unlocks_add_ons_and_connectivity_and_a_lapsed_one_keeps_only_the_add_ons()
    {
        var h = await NewAsync(D(2026, 1, 15));
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        await Apply(h, Event("evt_sub", BillingEventKind.SubscriptionChanged, customer, "sub_1", D(2026, 1, 1), D(2026, 1, 1), D(2026, 2, 1), "active", addOns: ["plus"], connectivity: true));
        await Apply(h, Paid("evt_inv", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1)));

        var active = h.Gate(tenant);
        active.Allows(PlusFeature, new ReleaseTrain(2026, 2)).Should().BeTrue();
        active.AllowsProviderSync().Should().BeTrue();
        (await h.Store.HasActiveSubscriptionAsync(tenant, default)).Should().BeTrue();

        await Apply(h, Event("evt_end", BillingEventKind.SubscriptionDeleted, customer, "sub_1", D(2026, 2, 1), endedAt: D(2026, 2, 1)));
        h.Clock.Now = D(2026, 4, 1);
        var lapsed = h.Gate(tenant);

        lapsed.Allows(PlusFeature, new ReleaseTrain(2026, 2)).Should().BeTrue("the add-on set in effect at the lapse is kept for covered trains");
        lapsed.AllowsProviderSync().Should().BeFalse();
        (await h.Store.HasActiveSubscriptionAsync(tenant, default)).Should().BeFalse();
    }

    [DockerFact]
    public async Task An_immediate_cancellation_cuts_the_paid_period_short_and_a_late_invoice_cannot_extend_it()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        await Apply(h, Paid("evt_1", customer, "sub_1", D(2026, 1, 1), D(2026, 2, 1)));

        await Apply(h, Event("evt_del", BillingEventKind.SubscriptionDeleted, customer, "sub_1", D(2026, 1, 10), endedAt: D(2026, 1, 10)));
        await Apply(h, Paid("evt_late", customer, "sub_1", D(2026, 2, 1), D(2026, 3, 1)));   // delivered late, after the cancel
        await Apply(h, Paid("evt_late_overlap", customer, "sub_1", D(2026, 1, 5), D(2026, 4, 1)));

        h.Store.Load(tenant)!.PaidPeriods.Should().BeEquivalentTo([new PaidPeriod(D(2026, 1, 1), D(2026, 1, 10)), new PaidPeriod(D(2026, 1, 5), D(2026, 1, 10))]);
    }

    [DockerFact]
    public async Task A_stale_subscription_update_never_overwrites_newer_state()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        await Apply(h, Event("evt_new", BillingEventKind.SubscriptionChanged, customer, "sub_1", D(2026, 1, 10), status: "active", addOns: ["plus"]));

        var stale = await Apply(h, Event("evt_old", BillingEventKind.SubscriptionChanged, customer, "sub_1", D(2026, 1, 5), status: "canceled", addOns: []));

        stale.Should().Be(BillingApplyOutcome.Ignored);
        await using var db = h.Directory.Create();
        var row = await db.Subscriptions.AsNoTracking().SingleAsync();
        row.Status.Should().Be("active");
        row.AddOnIds.Should().Equal("plus");
    }

    [DockerFact]
    public async Task A_failed_payment_marks_the_subscription_past_due_without_granting_paid_time()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);
        await Apply(h, Event("evt_sub", BillingEventKind.SubscriptionChanged, customer, "sub_1", D(2026, 1, 1), status: "active"));

        var outcome = await Apply(h, Event("evt_fail", BillingEventKind.InvoicePaymentFailed, customer, "sub_1", D(2026, 2, 1), D(2026, 2, 1), D(2026, 3, 1)));

        outcome.Should().Be(BillingApplyOutcome.Applied);
        (await CountAsync(h, "licences")).Should().Be(0);
        await using var db = h.Directory.Create();
        (await db.Subscriptions.AsNoTracking().SingleAsync()).Status.Should().Be("past_due");
    }

    [DockerFact]
    public async Task Checkout_completion_links_the_subscription_without_granting_anything()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);

        (await Apply(h, Event("evt_cs", BillingEventKind.CheckoutCompleted, customer, "sub_1", D(2026, 1, 1)))).Should().Be(BillingApplyOutcome.Applied);

        h.Store.Load(tenant).Should().BeNull("no invoice has been paid yet");
        (await h.Store.HasActiveSubscriptionAsync(tenant, default)).Should().BeFalse();
    }

    [DockerFact]
    public async Task Events_the_app_does_not_act_on_are_ignored_without_touching_the_database()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);

        (await Apply(h, Event("evt_other", BillingEventKind.Other, customer, null, D(2026, 1, 1)))).Should().Be(BillingApplyOutcome.Ignored);
        (await CountAsync(h, "billing_events")).Should().Be(0);
    }

    // ── standalone packages: paid periods must not depend on the base plan ──

    [DockerFact]
    public async Task A_connectivity_only_subscription_gets_paid_periods_and_can_sync_but_holds_no_base_feature()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);

        await Apply(h, Event("evt_sub", BillingEventKind.SubscriptionChanged, customer, "sub_c", D(2026, 3, 1), status: "active", connectivity: true, basePlan: false));
        (await Apply(h, Event("evt_inv", BillingEventKind.InvoicePaid, customer, "sub_c", D(2026, 3, 1), D(2026, 3, 1), D(2026, 4, 1), connectivity: true, basePlan: false)))
            .Should().Be(BillingApplyOutcome.Applied);

        var licence = h.Store.Load(tenant)!;
        licence.PaidPeriods.Should().ContainSingle("the paid invoice is paid time whichever lines it carries");
        licence.HasBasePlan.Should().BeFalse();
        licence.ConnectivityPaid.Should().BeTrue();

        var gate = h.Gate(tenant);
        gate.AllowsProviderSync().Should().BeTrue();
        gate.Allows(BaseFeature, new ReleaseTrain(2026, 2)).Should().BeFalse("connectivity alone does not buy the base plan's features");
    }

    [DockerFact]
    public async Task A_standalone_package_subscription_is_stored_and_grants_what_the_package_lists_and_connectivity()
    {
        var h = await NewAsync();
        var tenant = h.AddTenant();
        var customer = await MapCustomerAsync(h, tenant);

        await Apply(h, Event("evt_sub", BillingEventKind.SubscriptionChanged, customer, "sub_p", D(2026, 3, 1), status: "active", basePlan: false, packages: ["premium"]));
        await Apply(h, Event("evt_inv", BillingEventKind.InvoicePaid, customer, "sub_p", D(2026, 3, 1), D(2026, 3, 1), D(2026, 4, 1), basePlan: false, packages: ["premium"]));

        var licence = h.Store.Load(tenant)!;
        licence.PackageIds.Should().Equal("premium");
        licence.HasBasePlan.Should().BeFalse();

        var gate = h.Gate(tenant);
        gate.AllowsProviderSync().Should().BeTrue("the premium package includes connectivity");
        gate.Allows(BaseFeature, new ReleaseTrain(2026, 2)).Should().BeTrue("the premium package lists demo.base");
        gate.Allows(NewFeature, new ReleaseTrain(2026, 2)).Should().BeFalse();
    }

    // ── pure assembly ────────────────────────────────────────────────────────

    [Fact]
    public void Assemble_carries_the_base_flag_and_packages_of_the_subscriptions_that_are_billing()
    {
        var periods = new List<PaidPeriod> { new(D(2026, 1, 1), D(2026, 2, 1)) };
        var conn = new DirectorySubscriptionRecord { StripeSubscriptionId = "a", Status = "active", HasBasePlan = false, Connectivity = true, UpdatedUtc = D(2026, 1, 5) };
        var pkg = new DirectorySubscriptionRecord { StripeSubscriptionId = "b", Status = "active", HasBasePlan = false, PackageIds = ["premium"], UpdatedUtc = D(2026, 1, 6) };

        DirectoryBillingStore.Assemble(periods, [conn])!.HasBasePlan.Should().BeFalse();
        var both = DirectoryBillingStore.Assemble(periods, [conn, pkg])!;
        both.PackageIds.Should().Equal("premium");
        both.ConnectivityPaid.Should().BeTrue();
        DirectoryBillingStore.Assemble(periods, [new DirectorySubscriptionRecord { StripeSubscriptionId = "c", Status = "active", UpdatedUtc = D(2026, 1, 7) }])!
            .HasBasePlan.Should().BeTrue("a row stored before packages existed always had the base plan");
    }

    [Fact]
    public void Assemble_returns_nothing_without_paid_periods()
    {
        DirectoryBillingStore.Assemble([], []).Should().BeNull();
    }

    [Fact]
    public void Assemble_unions_add_ons_of_billing_subscriptions_and_falls_back_to_the_latest_after_a_lapse()
    {
        var periods = new List<PaidPeriod> { new(D(2026, 1, 1), D(2026, 2, 1)) };
        var older = new DirectorySubscriptionRecord { StripeSubscriptionId = "a", Status = "canceled", EndedUtc = D(2026, 1, 20), AddOnIds = ["plus"], UpdatedUtc = D(2026, 1, 20) };
        var newer = new DirectorySubscriptionRecord { StripeSubscriptionId = "b", Status = "canceled", EndedUtc = D(2026, 3, 1), AddOnIds = ["pro"], Connectivity = true, UpdatedUtc = D(2026, 3, 1) };

        var lapsed = DirectoryBillingStore.Assemble(periods, [older, newer])!;

        lapsed.AddOnIds.Should().Equal("pro");
        lapsed.ConnectivityPaid.Should().BeFalse("connectivity is a now-entitlement: nothing is billing");

        var live = new DirectorySubscriptionRecord { StripeSubscriptionId = "c", Status = "past_due", AddOnIds = ["max"], Connectivity = true, UpdatedUtc = D(2026, 4, 1) };
        var active = DirectoryBillingStore.Assemble(periods, [older, newer, live])!;

        active.AddOnIds.Should().Equal("max");
        active.ConnectivityPaid.Should().BeTrue();
    }
}
