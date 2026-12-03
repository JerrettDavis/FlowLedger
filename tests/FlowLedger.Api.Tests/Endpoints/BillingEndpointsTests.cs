using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FlowLedger.Api.Endpoints;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.Billing;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// ADR 0024 B2: the billing endpoints exist only when billing is on, the webhook is anonymous but signature-verified, replay tolerant and
/// idempotent, and nothing secret reaches a log. A fake <see cref="IBillingStore"/> and fake provider calls stand in for Stripe and the database: no network.
/// </summary>
public sealed class BillingEndpointsTests
{
    private const string WebhookSecret = "whsec_api_test_secret";
    private const string SecretKey = "sk_test_api_test_key";
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedTenant : ITenantContext
    {
        public Guid TenantId { get; } = BillingEndpointsTests.TenantId;

        public Guid UserId { get; } = Guid.NewGuid();
    }

    /// <summary>Signs every request in as a fixed user so the authorization middleware (which the route metadata needs) has something to evaluate.</summary>
    private sealed class AlwaysSignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-user")], "Test")), "Test")));
    }

    private sealed class NoTelemetry : IWebhookTelemetry
    {
        public void Record(ConnectorId connector, string outcome)
        {
        }
    }

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception) + exception);
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>In-memory store with the real contract: idempotent by event id, tenant only via the customer map.</summary>
    private sealed class FakeStore : IBillingStore
    {
        public Dictionary<string, Guid> Customers { get; } = [];

        public HashSet<string> Seen { get; } = [];

        public List<BillingWebhookEvent> Applied { get; } = [];

        public bool HasSubscription { get; set; }

        public Task<string?> FindCustomerAsync(Guid tenant, CancellationToken ct) =>
            Task.FromResult<string?>(Customers.FirstOrDefault(c => c.Value == tenant).Key);

        public Task<string> CustomerIdempotencyKeyAsync(Guid tenant, CancellationToken ct) => Task.FromResult("flc-opaque-key");

        public Task<string> SaveCustomerAsync(Guid tenant, string customerId, CancellationToken ct)
        {
            Customers[customerId] = tenant;
            return Task.FromResult(customerId);
        }

        public Task<bool> HasActiveSubscriptionAsync(Guid tenant, CancellationToken ct) => Task.FromResult(HasSubscription);

        public Task<BillingApplyOutcome> ApplyAsync(BillingWebhookEvent evt, CancellationToken ct)
        {
            if (evt.CustomerId is null || !Customers.ContainsKey(evt.CustomerId))
            {
                return Task.FromResult(BillingApplyOutcome.UnknownCustomer);
            }

            if (!Seen.Add(evt.EventId))
            {
                return Task.FromResult(BillingApplyOutcome.Duplicate);
            }

            Applied.Add(evt);
            return Task.FromResult(BillingApplyOutcome.Applied);
        }
    }

    private sealed class FakeProvider : IBillingProvider
    {
        public List<IReadOnlyList<CheckoutLine>> Checkouts { get; } = [];

        public int CustomersCreated { get; private set; }

        public List<string> IdempotencyKeys { get; } = [];

        public Task<string> CreateCustomerAsync(string idempotencyKey, CancellationToken ct)
        {
            IdempotencyKeys.Add(idempotencyKey);
            return Task.FromResult($"cus_{++CustomersCreated}");
        }

        public Task<Uri> CreateCheckoutSessionAsync(string customerId, IReadOnlyList<CheckoutLine> lines, CancellationToken ct)
        {
            Checkouts.Add(lines);
            return Task.FromResult(new Uri("https://checkout.stripe.test/c/pay_1"));
        }

        public Task<Uri> CreatePortalSessionAsync(string customerId, CancellationToken ct) => Task.FromResult(new Uri("https://billing.stripe.test/p/session_1"));

        public BillingWebhookEvent VerifyWebhook(ReadOnlySpan<byte> body, string? signatureHeader) => throw new NotSupportedException();
    }

    private static BillingOptions BillingConfig(BillingMode mode = BillingMode.Enabled) => new()
    {
        Mode = mode,
        AppReleaseTrain = "2026.1",
        Trains = [new() { Train = "2026.1", ReleasedOn = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) }],
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m, PriceId = "price_base" },
        AddOns = [new() { Id = "plus", Name = "Plus", MonthlyPrice = 10m, PriceId = "price_plus" }],
        Connectivity = new() { MonthlyMinimum = 5m, Included = false, PriceId = "price_conn" },
        Licence = new() { AccrualMode = LicenceAccrualMode.Monthly, MonthsPerTrain = 12 },
        Stripe = new()
        {
            SecretKey = SecretKey,
            WebhookSecret = WebhookSecret,
            SuccessUrl = "https://flow.example.test/ok",
            CancelUrl = "https://flow.example.test/cancel",
            PortalReturnUrl = "https://flow.example.test/settings",
        },
    };

    private sealed record Host(WebApplication App, HttpClient Client, FakeStore Store, FakeProvider Provider, CapturingLogs Logs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static async Task<Host> StartAsync(BillingOptions options, bool realProvider)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var logs = new CapturingLogs();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(logs);

        var store = new FakeStore();
        var fake = new FakeProvider();
        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton<TimeProvider>(new FixedTime(Now));
        builder.Services.AddSingleton<ITenantContext>(new FixedTenant());
        builder.Services.AddSingleton<IWebhookTelemetry>(new NoTelemetry());
        builder.Services.AddSingleton(new WebhookAbuseLimiter(invalidPerIpPerMinute: 3, verifiedPerProviderPerMinute: 100));
        builder.Services.AddSingleton(new BillingCatalogue(options));
        builder.Services.AddSingleton<IBillingStore>(store);
        builder.Services.AddSingleton<IBillingProvider>(realProvider
            ? new StripeBillingProvider(options, new BillingCatalogue(options), new FixedTime(Now))
            : fake);

        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, AlwaysSignedIn>("Test", _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBillingEndpoints();
        await app.StartAsync();
        return new Host(app, app.GetTestClient(), store, fake, logs);
    }

    private static string Sign(string body, DateTimeOffset at, string secret = WebhookSecret)
    {
        var t = at.ToUnixTimeSeconds();
        return $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}")))}";
    }

    private static string InvoicePaid(string eventId, string customer, string? metadataTenant = null) => new System.Text.Json.Nodes.JsonObject
    {
        ["id"] = eventId,
        ["type"] = "invoice.paid",
        ["created"] = Now.ToUnixTimeSeconds(),
        ["data"] = new System.Text.Json.Nodes.JsonObject
        {
            ["object"] = new System.Text.Json.Nodes.JsonObject
            {
                ["customer"] = customer,
                ["subscription"] = "sub_1",
                ["metadata"] = new System.Text.Json.Nodes.JsonObject { ["tenant"] = metadataTenant },
                ["lines"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["data"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    {
                        ["period"] = new System.Text.Json.Nodes.JsonObject { ["start"] = Now.ToUnixTimeSeconds(), ["end"] = Now.AddDays(30).ToUnixTimeSeconds() },
                        ["price"] = new System.Text.Json.Nodes.JsonObject { ["id"] = "price_base" },
                    }),
                },
            },
        },
    }.ToJsonString();

    private static Task<HttpResponseMessage> PostWebhook(Host host, string body, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, BillingEndpoints.WebhookRoute) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (signature is not null)
        {
            request.Headers.Add(BillingEndpoints.SignatureHeader, signature);
        }

        return host.Client.SendAsync(request);
    }

    // ── presence ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task While_billing_is_Disabled_no_billing_route_is_mapped_and_nothing_answers()
    {
        await using var host = await StartAsync(BillingConfig(BillingMode.Disabled), realProvider: false);

        var routes = ((IEndpointRouteBuilder)host.App).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        routes.Should().BeEmpty();
        (await host.Client.PostAsync(BillingEndpoints.WebhookRoute, new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.PostAsync(BillingEndpoints.CheckoutRoute, JsonContent.Create(new { }))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.PostAsync(BillingEndpoints.PortalRoute, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task When_enabled_exactly_four_routes_exist_and_only_the_webhook_is_anonymous_and_rate_limited()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: false);

        var routes = ((IEndpointRouteBuilder)host.App).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .ToDictionary(e => "/" + e.RoutePattern.RawText!.TrimStart('/'));

        routes.Keys.Should().BeEquivalentTo(BillingEndpoints.CheckoutRoute, BillingEndpoints.PortalRoute, BillingEndpoints.WebhookRoute, BillingEndpoints.MarginRoute);
        routes[BillingEndpoints.MarginRoute].Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
        routes[BillingEndpoints.MarginRoute].Metadata.GetMetadata<IAuthorizeData>().Should().NotBeNull();
        routes[BillingEndpoints.CheckoutRoute].Metadata.GetMetadata<IAuthorizeData>().Should().NotBeNull();
        routes[BillingEndpoints.PortalRoute].Metadata.GetMetadata<IAuthorizeData>().Should().NotBeNull();
        routes[BillingEndpoints.CheckoutRoute].Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
        routes[BillingEndpoints.PortalRoute].Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
        routes[BillingEndpoints.WebhookRoute].Metadata.GetMetadata<IAllowAnonymous>().Should().NotBeNull();
        routes[BillingEndpoints.WebhookRoute].Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName.Should().Be("webhook");
        routes[BillingEndpoints.CheckoutRoute].Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName.Should().Be("write");
    }

    // ── webhook ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_missing_or_wrong_signature_is_401_and_changes_nothing()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        host.Store.Customers["cus_1"] = TenantId;
        var body = InvoicePaid("evt_1", "cus_1");

        (await PostWebhook(host, body, signature: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PostWebhook(host, body, Sign(body, Now, secret: "whsec_other"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PostWebhook(host, body + " ", Sign(body, Now))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        host.Store.Applied.Should().BeEmpty();
    }

    [Fact]
    public async Task Repeated_bad_signatures_from_one_address_are_throttled_to_429()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        var body = InvoicePaid("evt_1", "cus_1");

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            codes.Add((await PostWebhook(host, body, "t=1,v1=00")).StatusCode);
        }

        codes.Should().Contain(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_validly_signed_but_replayed_old_delivery_is_refused()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        host.Store.Customers["cus_1"] = TenantId;
        var body = InvoicePaid("evt_1", "cus_1");

        var response = await PostWebhook(host, body, Sign(body, Now.AddHours(-1)));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        host.Store.Applied.Should().BeEmpty();
    }

    [Fact]
    public async Task A_valid_delivery_is_applied_once_and_a_redelivery_is_acknowledged_as_a_duplicate()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        host.Store.Customers["cus_1"] = TenantId;
        var body = InvoicePaid("evt_1", "cus_1");
        var signature = Sign(body, Now);

        var first = await PostWebhook(host, body, signature);
        var second = await PostWebhook(host, body, signature);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString().Should().Be("applied");
        second.StatusCode.Should().Be(HttpStatusCode.OK, "Stripe must get a 2xx or it keeps retrying");
        (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString().Should().Be("duplicate");
        host.Store.Applied.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unknown_customer_is_acknowledged_without_effect_even_when_metadata_names_a_real_tenant()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        host.Store.Customers["cus_known"] = TenantId;
        var body = InvoicePaid("evt_1", "cus_stranger", metadataTenant: TenantId.ToString());

        var response = await PostWebhook(host, body, Sign(body, Now));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString().Should().Be("unknowncustomer");
        host.Store.Applied.Should().BeEmpty("the tenant is resolved by customer id only, never from payload metadata");
    }

    [Fact]
    public async Task A_signed_but_malformed_body_is_a_400_not_a_500()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        const string body = "{ not json";

        (await PostWebhook(host, body, Sign(body, Now))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_oversized_body_is_refused_before_any_signature_work()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        var body = new string('x', ApiLimits.WebhookBodyBytes + 1);

        (await PostWebhook(host, body, Sign(body, Now))).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task No_secret_signature_or_payload_value_is_ever_logged()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: true);
        host.Store.Customers["cus_1"] = TenantId;
        var body = InvoicePaid("evt_1", "cus_1");
        var good = Sign(body, Now);
        var bad = Sign(body, Now, secret: "whsec_other");

        await PostWebhook(host, body, good);
        await PostWebhook(host, body, bad);
        await PostWebhook(host, body, null);
        await PostWebhook(host, "{ not json", Sign("{ not json", Now));

        var log = string.Join('\n', host.Logs.Lines);
        log.Should().NotBeEmpty();
        log.Should().NotContain(WebhookSecret).And.NotContain(SecretKey).And.NotContain("whsec_other")
            .And.NotContain(good).And.NotContain(bad).And.NotContain("cus_1").And.NotContain("price_base");
    }

    // ── checkout and portal ──────────────────────────────────────────────────

    [Fact]
    public async Task Checkout_builds_lines_from_configured_price_ids_creates_the_customer_once_and_returns_the_hosted_url()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: false);

        var first = await host.Client.PostAsJsonAsync(BillingEndpoints.CheckoutRoute, new { addOns = new[] { "plus" }, includeConnectivity = true });
        var second = await host.Client.PostAsJsonAsync(BillingEndpoints.CheckoutRoute, new { addOns = Array.Empty<string>(), includeConnectivity = false });

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString().Should().Be("https://checkout.stripe.test/c/pay_1");
        host.Provider.CustomersCreated.Should().Be(1, "the second checkout reuses the mapped customer");
        host.Provider.IdempotencyKeys.Should().ContainSingle().Which.Should().NotContain(TenantId.ToString("N"), "the ledger tenant id must never reach the processor");
        host.Provider.Checkouts[0].Select(l => l.PriceId).Should().Equal("price_base", "price_plus", "price_conn");
        host.Provider.Checkouts[1].Select(l => l.PriceId).Should().Equal("price_base");
        second.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Checkout_refuses_an_unknown_add_on_and_a_tenant_that_already_subscribes()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: false);

        (await host.Client.PostAsJsonAsync(BillingEndpoints.CheckoutRoute, new { addOns = new[] { "platinum" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        host.Store.HasSubscription = true;
        (await host.Client.PostAsJsonAsync(BillingEndpoints.CheckoutRoute, new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        host.Provider.Checkouts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_portal_needs_an_existing_billing_account()
    {
        await using var host = await StartAsync(BillingConfig(), realProvider: false);

        (await host.Client.PostAsync(BillingEndpoints.PortalRoute, null)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        host.Store.Customers["cus_1"] = TenantId;
        var response = await host.Client.PostAsync(BillingEndpoints.PortalRoute, null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString().Should().Be("https://billing.stripe.test/p/session_1");
    }

    // ── startup validation ───────────────────────────────────────────────────

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static readonly (string, string?)[] CompleteBilling =
    [
        ("Billing:Mode", "Enabled"),
        ("Billing:AppReleaseTrain", "2026.1"),
        ("Billing:Trains:0:Train", "2026.1"),
        ("Billing:Trains:0:ReleasedOn", "2026-01-01T00:00:00+00:00"),
        ("Billing:BasePlan:Name", "Base"),
        ("Billing:BasePlan:PriceId", "price_base"),
        ("Billing:Connectivity:Included", "true"),
        ("Billing:Licence:MonthsPerTrain", "12"),
        ("Billing:Stripe:SecretKey", SecretKey),
        ("Billing:Stripe:WebhookSecret", WebhookSecret),
        ("Billing:Stripe:SuccessUrl", "https://flow.example.test/ok"),
        ("Billing:Stripe:CancelUrl", "https://flow.example.test/cancel"),
        ("Billing:Stripe:PortalReturnUrl", "https://flow.example.test/settings"),
    ];

    [Fact]
    public void Disabled_by_default_registers_no_store_provider_or_stripe_client()
    {
        var services = new ServiceCollection();

        services.AddFlowLedgerBilling(Config());

        services.Should().NotContain(d => d.ServiceType == typeof(IBillingProvider) || d.ServiceType == typeof(IBillingStore) || d.ServiceType == typeof(ILicenceStore));
        services.Should().Contain(d => d.ServiceType == typeof(IEntitlementService));
    }

    [Fact]
    public void Enabled_without_Stripe_settings_refuses_to_start_and_names_the_missing_settings_not_secret_values()
    {
        var act = () => new ServiceCollection().AddFlowLedgerBilling(Config(
            ("Billing:Mode", "Enabled"), ("TenantProtection:Directory", "true")));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Billing:Stripe:SecretKey*").WithMessage("*Billing:Stripe:WebhookSecret*").WithMessage("*Billing:BasePlan:PriceId*");
    }

    [Fact]
    public void Enabled_without_the_tenant_directory_refuses_to_start()
    {
        var act = () => new ServiceCollection().AddFlowLedgerBilling(Config(CompleteBilling));

        act.Should().Throw<InvalidOperationException>().WithMessage("*TenantProtection:Directory*");
    }

    [Fact]
    public void A_complete_Enabled_configuration_with_the_directory_replaces_the_empty_licence_provider()
    {
        var services = new ServiceCollection();

        services.AddFlowLedgerBilling(Config([.. CompleteBilling, ("TenantProtection:Directory", "true")]));

        services.Single(d => d.ServiceType == typeof(ILicenceProvider)).ImplementationType.Should().BeNull("the durable provider is a factory registration, not the empty NoLicenceProvider");
        services.Should().Contain(d => d.ServiceType == typeof(IEntitlementService));
    }
}
