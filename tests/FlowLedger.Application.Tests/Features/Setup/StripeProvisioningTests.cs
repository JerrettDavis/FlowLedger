using FlowLedger.Application.Features.Setup;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>Stripe provisioning from the billing catalogue (#338) against an in-memory Stripe: idempotent, dry run first, secrets sealed and never echoed. No network, no real keys.</summary>
public sealed class StripeProvisioningTests
{
    private const string TestKey = "sk_test_FAKE_not_a_real_key_0001";
    private const string LiveKey = "sk_live_FAKE_not_a_real_key_0002";
    private const string SecretValue = "whsec_FAKE_generated_secret_0003";

    private sealed class FakeStripe : IStripeProvisioningClient
    {
        public Dictionary<string, StripeProductRef> Products { get; } = [];

        public Dictionary<string, StripePriceRef> Prices { get; } = [];

        public List<StripeWebhookRef> Webhooks { get; } = [];

        public StripePortalRef? Portal { get; set; }

        public List<string> Writes { get; } = [];

        public string? FailWith { get; set; }

        private int _next = 1;

        public Task<StripeProductRef?> FindProductAsync(string secretKey, string catalogueId, CancellationToken ct) =>
            Task.FromResult(Products.GetValueOrDefault(catalogueId));

        public Task<StripeProductRef> CreateProductAsync(string secretKey, string catalogueId, string name, CancellationToken ct)
        {
            Writes.Add("product:" + catalogueId);
            return Task.FromResult(Products[catalogueId] = new StripeProductRef("prod_" + _next++, name));
        }

        public Task<StripePriceRef?> FindPriceAsync(string secretKey, string lookupKey, CancellationToken ct) =>
            Task.FromResult(Prices.GetValueOrDefault(lookupKey));

        public Task<StripePriceRef> CreatePriceAsync(string secretKey, string productId, string lookupKey, string catalogueId, long unitAmount, string currency, bool transferLookupKey, CancellationToken ct)
        {
            if (FailWith is not null)
            {
                throw new SetupProbeException(FailWith);
            }

            Writes.Add("price:" + lookupKey + (transferLookupKey ? ":transfer" : string.Empty));
            return Task.FromResult(Prices[lookupKey] = new StripePriceRef("price_" + _next++, productId, unitAmount, currency, true, true, "month"));
        }

        public Task<StripeWebhookRef?> FindWebhookAsync(string secretKey, string url, CancellationToken ct) =>
            Task.FromResult(Webhooks.FirstOrDefault(w => w.Url == url));

        public Task<StripeWebhookCreated> CreateWebhookAsync(string secretKey, string url, IReadOnlyList<string> events, CancellationToken ct)
        {
            Writes.Add("webhook:create");
            Webhooks.Add(new StripeWebhookRef("we_" + _next, url, events, "enabled"));
            return Task.FromResult(new StripeWebhookCreated("we_" + _next++, SecretValue));
        }

        public Task SetWebhookEventsAsync(string secretKey, string webhookId, IReadOnlyList<string> events, CancellationToken ct)
        {
            Writes.Add("webhook:events");
            var i = Webhooks.FindIndex(w => w.Id == webhookId);
            Webhooks[i] = Webhooks[i] with { Events = events };
            return Task.CompletedTask;
        }

        public Task DeleteWebhookAsync(string secretKey, string webhookId, CancellationToken ct)
        {
            Writes.Add("webhook:delete");
            Webhooks.RemoveAll(w => w.Id == webhookId);
            return Task.CompletedTask;
        }

        public Task<StripePortalRef?> FindPortalAsync(string secretKey, CancellationToken ct) => Task.FromResult(Portal);

        public Task<StripePortalRef> UpsertPortalAsync(string secretKey, string? existingId, string returnUrl, CancellationToken ct)
        {
            Writes.Add(existingId is null ? "portal:create" : "portal:update");
            return Task.FromResult(Portal = new StripePortalRef(existingId ?? "bpc_" + _next++, returnUrl));
        }
    }

    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public Dictionary<string, SetupStepState> States { get; } = [];

        public bool CanStoreSecrets { get; set; } = true;

        public Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStepState>>([.. States.Values]);

        public Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStoredValue>>([.. Values.Values]);

        public Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct)
        {
            foreach (var w in writes)
            {
                if (w.Value is null)
                {
                    Values.Remove(w.ConfigKey);
                }
                else
                {
                    Values[w.ConfigKey] = new SetupStoredValue(w.ConfigKey, stepId, w.Value, w.IsSecret, now);
                }
            }

            States[stepId] = new SetupStepState(stepId, SetupStepStatus.InProgress, null, null, now);
            return Task.CompletedTask;
        }

        public Task SetStateAsync(SetupStepState state, CancellationToken ct)
        {
            States[state.StepId] = state;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHost : ISetupHost
    {
        public Dictionary<string, string> Environment { get; } = [];

        public Dictionary<string, string> Config { get; } = [];

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => Environment.GetValueOrDefault(configKey);

        public string? ConfigValue(string configKey) => Environment.GetValueOrDefault(configKey) ?? Config.GetValueOrDefault(configKey);
    }

    private sealed class NoBillingProblems : ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending) => [];
    }

    private sealed class FixedVerifier(bool ok) : ISetupVerifier
    {
        public string Id => SetupRegistry.Stripe;

        public int Calls { get; private set; }

        public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new SetupVerifyResult(ok, ok ? "verified" : "price missing"));
        }
    }

    private static (StripeProvisioningService Service, FakeStripe Stripe, MemoryStore Store, FakeHost Host, FixedVerifier Verifier) Build(string key = TestKey, bool verifies = true)
    {
        var store = new MemoryStore();
        var host = new FakeHost();
        var stripe = new FakeStripe();
        var verifier = new FixedVerifier(verifies);
        var setup = new SetupService(store, host, [verifier], new NoBillingProblems(), TimeProvider.System, NullLogger<SetupService>.Instance);
        var now = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        store.Values["Billing:Stripe:SecretKey"] = new SetupStoredValue("Billing:Stripe:SecretKey", "stripe", key, true, now);
        foreach (var url in new[] { "Billing:Stripe:SuccessUrl", "Billing:Stripe:CancelUrl", "Billing:Stripe:PortalReturnUrl" })
        {
            store.Values[url] = new SetupStoredValue(url, "stripe", "https://flow.example.test/x", false, now);
        }

        store.Values["Signup:PublicBaseUrl"] = new SetupStoredValue("Signup:PublicBaseUrl", "public-base-url", "https://flow.example.test/", false, now);
        host.Config["Billing:BasePlan:Name"] = "Base";
        host.Config["Billing:BasePlan:MonthlyPrice"] = "5";
        host.Config["Billing:AddOns:0:Id"] = "tax";
        host.Config["Billing:AddOns:0:Name"] = "Tax";
        host.Config["Billing:AddOns:0:MonthlyPrice"] = "5";
        host.Config["Billing:Packages:0:Id"] = "business";
        host.Config["Billing:Packages:0:Name"] = "Business";
        host.Config["Billing:Packages:0:MonthlyPrice"] = "10.50";
        host.Config["Billing:Connectivity:Included"] = "true";
        host.Config["Billing:Connectivity:Standalone"] = "true";
        host.Config["Billing:Connectivity:MonthlyMinimum"] = "5";
        return (new StripeProvisioningService(store, host, stripe, setup, TimeProvider.System), stripe, store, host, verifier);
    }

    [Fact]
    public void The_catalogue_reader_lists_base_connectivity_addons_and_packages_with_stable_lookup_keys()
    {
        var (_, _, _, host, _) = Build();

        var items = StripeCatalogueReader.Read(host);

        items.Select(i => i.LookupKey).Should().Equal("flowledger_base_monthly", "flowledger_connectivity_monthly", "flowledger_addon_tax_monthly", "flowledger_package_business_monthly");
        items.Single(i => i.Id == "business").UnitAmount.Should().Be(1050);
    }

    [Fact]
    public void Connectivity_is_not_a_line_when_included_and_not_standalone()
    {
        var (_, _, _, host, _) = Build();
        host.Config["Billing:Connectivity:Standalone"] = "false";

        StripeCatalogueReader.Read(host).Select(i => i.CatalogueId).Should().NotContain("connectivity");
    }

    [Fact]
    public async Task A_dry_run_reads_only_and_plans_every_create()
    {
        var (service, stripe, store, _, verifier) = Build();

        var result = await service.RunAsync(true, false, default);

        result.Ok.Should().BeTrue();
        result.Value!.DryRun.Should().BeTrue();
        stripe.Writes.Should().BeEmpty();
        verifier.Calls.Should().Be(0);
        store.Values.Keys.Should().NotContain("Billing:BasePlan:PriceId").And.NotContain("Billing:Stripe:WebhookSecret");
        result.Value.Actions.Select(a => a.Operation).Should().OnlyContain(o => o == "create");
        result.Value.Actions.Should().HaveCount(6); // four prices, webhook, portal
        store.Values.Keys.Should().NotContain(SetupRegistry.RehearsalFlag("stripe", "status"), "a preview is not a rehearsal result");
    }

    [Fact]
    public async Task Apply_creates_everything_saves_price_ids_and_the_sealed_webhook_secret_then_verifies()
    {
        var (service, stripe, store, _, verifier) = Build();

        var result = await service.RunAsync(false, false, default);

        result.Ok.Should().BeTrue();
        result.Value!.Ok.Should().BeTrue();
        stripe.Prices.Should().HaveCount(4);
        stripe.Webhooks.Single().Url.Should().Be("https://flow.example.test/api/billing/stripe/webhook");
        stripe.Webhooks.Single().Events.Should().Contain("invoice.payment_failed");
        stripe.Portal!.ReturnUrl.Should().Be("https://flow.example.test/x");
        store.Values["Billing:BasePlan:PriceId"].Value.Should().Be(stripe.Prices["flowledger_base_monthly"].Id);
        store.Values["Billing:Connectivity:PriceId"].Value.Should().Be(stripe.Prices["flowledger_connectivity_monthly"].Id);
        store.Values[SetupRegistry.AddOnPricesKey].Value.Should()
            .Be($"tax={stripe.Prices["flowledger_addon_tax_monthly"].Id}, business={stripe.Prices["flowledger_package_business_monthly"].Id}");
        store.Values["Billing:Stripe:WebhookSecret"].Value.Should().Be(SecretValue);
        store.Values["Billing:Stripe:WebhookSecret"].IsSecret.Should().BeTrue();
        verifier.Calls.Should().Be(1);
        result.Value.Verification!.Ok.Should().BeTrue();
        System.Text.Json.JsonSerializer.Serialize(result.Value).Should().NotContain(SecretValue).And.NotContain(TestKey);
        store.Values[SetupRegistry.RehearsalFlag("stripe", "status")].Value.Should().Be("passed");
        store.Values[SetupRegistry.RehearsalFlag("stripe", "mode")].Value.Should().Be("test");
        store.Values.Where(v => v.Key.Contains("rehearsal", StringComparison.Ordinal)).Should().OnlyContain(v => !v.Value.IsSecret && !(v.Value.Value ?? "").Contains(SecretValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_apply_creates_nothing_new()
    {
        var (service, stripe, store, _, _) = Build();
        await service.RunAsync(false, false, default);
        var writes = stripe.Writes.Count;
        store.Values["Billing:Stripe:WebhookSecret"].Value.Should().Be(SecretValue);

        var again = await service.RunAsync(false, false, default);

        again.Value!.Ok.Should().BeTrue();
        stripe.Writes.Should().HaveCount(writes);
        again.Value.Actions.Select(a => a.Operation).Should().OnlyContain(o => o == "reuse");
        stripe.Prices.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_changed_catalogue_price_warns_and_never_swaps_the_existing_price()
    {
        var (service, stripe, _, host, _) = Build();
        await service.RunAsync(false, false, default);
        host.Config["Billing:BasePlan:MonthlyPrice"] = "7";
        var writes = stripe.Writes.Count;

        var result = await service.RunAsync(false, false, default);

        result.Value!.Actions.Single(a => a.Target.Contains("base", StringComparison.Ordinal)).Operation.Should().Be("warn");
        stripe.Writes.Should().HaveCount(writes);
    }

    [Fact]
    public async Task An_archived_price_is_replaced_by_moving_its_lookup_key()
    {
        var (service, stripe, _, _, _) = Build();
        await service.RunAsync(false, false, default);
        stripe.Prices["flowledger_base_monthly"] = stripe.Prices["flowledger_base_monthly"] with { Active = false };

        var result = await service.RunAsync(false, false, default);

        result.Value!.Ok.Should().BeTrue();
        stripe.Writes.Should().Contain("price:flowledger_base_monthly:transfer");
        stripe.Prices["flowledger_base_monthly"].Active.Should().BeTrue();
    }

    [Fact]
    public async Task An_existing_webhook_with_no_saved_secret_fails_clearly_and_replace_recreates_it()
    {
        var (service, stripe, store, _, _) = Build();
        stripe.Webhooks.Add(new StripeWebhookRef("we_old", "https://flow.example.test/api/billing/stripe/webhook", ["invoice.paid"], "enabled"));

        var blocked = await service.RunAsync(false, false, default);

        blocked.Value!.Ok.Should().BeFalse();
        blocked.Value.Actions.Single(a => a.Target == "Webhook endpoint").Detail.Should().Contain("signing secret").And.Contain("replace");
        stripe.Writes.Should().NotContain("webhook:delete");
        store.Values.Should().NotContainKey("Billing:Stripe:WebhookSecret");

        var replaced = await service.RunAsync(false, true, default);

        replaced.Value!.Ok.Should().BeTrue();
        stripe.Writes.Should().Contain("webhook:delete");
        store.Values["Billing:Stripe:WebhookSecret"].Value.Should().Be(SecretValue);
    }

    [Fact]
    public async Task A_known_secret_keeps_the_endpoint_and_only_adds_missing_events()
    {
        var (service, stripe, store, _, _) = Build();
        stripe.Webhooks.Add(new StripeWebhookRef("we_old", "https://flow.example.test/api/billing/stripe/webhook", ["invoice.paid"], "enabled"));
        store.Values["Billing:Stripe:WebhookSecret"] = new SetupStoredValue("Billing:Stripe:WebhookSecret", "stripe", "whsec_FAKE_existing", true, new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));

        var result = await service.RunAsync(false, false, default);

        result.Value!.Ok.Should().BeTrue();
        stripe.Writes.Should().Contain("webhook:events").And.NotContain("webhook:create");
        stripe.Webhooks.Single().Events.Should().Contain("checkout.session.completed");
        store.Values["Billing:Stripe:WebhookSecret"].Value.Should().Be("whsec_FAKE_existing");
    }

    [Fact]
    public async Task A_live_key_is_refused_until_live_mode_is_confirmed_and_nothing_is_called()
    {
        var (service, stripe, store, _, _) = Build(LiveKey);

        var refused = await service.RunAsync(true, false, default);

        refused.Status.Should().Be(409);
        refused.Detail.Should().NotContain(LiveKey);
        stripe.Writes.Should().BeEmpty();

        store.Values[SetupRegistry.LiveConfirmedFlag] = new SetupStoredValue(SetupRegistry.LiveConfirmedFlag, "stripe", "true", false, new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
        (await service.RunAsync(true, false, default)).Value!.Mode.Should().Be("live");
    }

    [Fact]
    public async Task Without_an_encryption_key_apply_is_refused_before_anything_is_created_but_a_dry_run_works()
    {
        var (service, stripe, store, _, _) = Build();
        store.CanStoreSecrets = false;

        (await service.RunAsync(false, false, default)).Status.Should().Be(409);
        stripe.Writes.Should().BeEmpty();
        (await service.RunAsync(true, false, default)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Missing_key_or_public_address_or_prices_are_reported_before_any_call()
    {
        var (service, stripe, store, host, _) = Build();
        host.Config["Billing:AddOns:0:MonthlyPrice"] = "0";
        (await service.RunAsync(true, false, default)).Status.Should().Be(400);

        host.Config["Billing:AddOns:0:MonthlyPrice"] = "5";
        store.Values.Remove("Signup:PublicBaseUrl");
        (await service.RunAsync(true, false, default)).Status.Should().Be(409);

        store.Values.Remove("Billing:Stripe:SecretKey");
        (await service.RunAsync(true, false, default)).Status.Should().Be(400);
        stripe.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stripe_failure_is_reported_without_the_key_and_nothing_further_runs()
    {
        var (service, stripe, store, _, verifier) = Build();
        stripe.FailWith = "The Stripe key may not use v1/prices.";

        var result = await service.RunAsync(false, false, default);

        result.Value!.Ok.Should().BeFalse();
        result.Value.Actions.Should().Contain(a => a.Operation == "fail" && a.Detail.Contains("may not use", StringComparison.Ordinal));
        verifier.Calls.Should().Be(0);
        store.Values.Should().NotContainKey("Billing:Stripe:WebhookSecret");
    }

    [Fact]
    public async Task Env_locked_fields_are_not_overwritten_and_say_so()
    {
        var (service, _, store, host, _) = Build();
        host.Environment["Billing:BasePlan:PriceId"] = "price_fromenv";

        var result = await service.RunAsync(false, false, default);

        store.Values.Should().NotContainKey("Billing:BasePlan:PriceId");
        result.Value!.Actions.Should().Contain(a => a.Operation == "skip" && a.Detail.Contains("Billing__BasePlan__PriceId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_verification_after_apply_makes_the_outcome_not_ok()
    {
        var (service, _, _, _, _) = Build(verifies: false);

        var result = await service.RunAsync(false, false, default);

        result.Value!.Ok.Should().BeFalse();
        result.Value.Verification!.Message.Should().Contain("price missing");
    }
}
