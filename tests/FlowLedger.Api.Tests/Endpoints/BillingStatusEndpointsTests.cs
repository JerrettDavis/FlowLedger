using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FlowLedger.Api.Endpoints;
using FlowLedger.Application.Features.Billing;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// ADR 0024 B4: <c>GET /api/billing/status</c> on a minimal host (real <see cref="StoredLicenceProvider"/> and entitlement service, a fake licence
/// store keyed by tenant, the tenant read from a request header): each licence scenario, tenant isolation, and the Disabled default mapping nothing.
/// </summary>
public sealed class BillingStatusEndpointsTests
{
    private const string TenantHeader = "X-Test-Tenant";
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    private static DateTimeOffset D(int y, int m, int d) => new(y, m, d, 0, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class HeaderTenant(IHttpContextAccessor accessor) : ITenantContext
    {
        public Guid TenantId => Guid.Parse(accessor.HttpContext!.Request.Headers[TenantHeader].ToString());

        public Guid UserId => Guid.Empty;
    }

    private sealed class AlwaysSignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-user")], "Test")), "Test")));
    }

    private sealed class FakeLicenceStore(Dictionary<Guid, LicenceRecord> licences) : ILicenceStore
    {
        public LicenceRecord? Load(Guid tenant) => licences.GetValueOrDefault(tenant);
    }

    private static BillingOptions Config(BillingMode mode = BillingMode.Enabled, bool connectivityIncluded = false) => new()
    {
        Mode = mode,
        AppReleaseTrain = "2026.1",
        Trains =
        [
            new() { Train = "2025.1", ReleasedOn = D(2025, 1, 1) },
            new() { Train = "2026.1", ReleasedOn = D(2026, 1, 1) },
        ],
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m, PriceId = "price_base", Features = ["tax.estimator"] },
        AddOns = [new() { Id = "plus", Name = "Plus", MonthlyPrice = 10m, PriceId = "price_plus" }],
        Connectivity = new() { MonthlyMinimum = 5m, Included = connectivityIncluded, PriceId = "price_conn" },
        Licence = new() { AccrualMode = LicenceAccrualMode.Monthly, MonthsPerTrain = 12 },
        Stripe = new() { SecretKey = "sk_test_status_secret", WebhookSecret = "whsec_status_secret" },
    };

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(BillingOptions options, Dictionary<Guid, LicenceRecord> licences)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton<TimeProvider>(new FixedTime(Now));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ITenantContext, HeaderTenant>();
        builder.Services.AddSingleton<ILicenceStore>(new FakeLicenceStore(licences));
        builder.Services.AddSingleton<ILicenceProvider>(sp =>
        {
            var accessor = sp.GetRequiredService<IHttpContextAccessor>();
            return new StoredLicenceProvider(sp.GetRequiredService<ILicenceStore>(), () => accessor.HttpContext?.RequestServices.GetService<ITenantContext>()?.TenantId);
        });
        builder.Services.AddSingleton<IEntitlementService>(sp => new EntitlementService(options, sp.GetRequiredService<ILicenceProvider>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new SubscriptionStatusService(
            options, sp.GetRequiredService<ILicenceProvider>(), sp.GetRequiredService<IEntitlementService>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, AlwaysSignedIn>("Test", _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBillingStatusEndpoints();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, Guid tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BillingStatusEndpoints.StatusRoute);
        request.Headers.Add(TenantHeader, tenant.ToString());
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static LicenceRecord Licence(DateTimeOffset start, DateTimeOffset end, bool connectivity, params string[] addOns) =>
        new([new PaidPeriod(start, end)], addOns, connectivity);

    [Fact]
    public async Task Disabled_billing_maps_no_status_route()
    {
        var (app, client) = await StartAsync(Config(BillingMode.Disabled), []);
        await using var _ = app;

        app.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Should().NotContain(e => e.RoutePattern.RawText!.Contains("billing", StringComparison.Ordinal));
        using var response = await client.GetAsync(BillingStatusEndpoints.StatusRoute);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_tenant_with_no_purchases_is_never_subscribed_and_cannot_sync()
    {
        var (app, client) = await StartAsync(Config(), []);
        await using var _ = app;

        var body = await GetAsync(client, TenantA);

        body.GetProperty("state").GetString().Should().Be("never");
        body.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("coveredTrain").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("connectivity").GetProperty("syncAllowed").GetBoolean().Should().BeFalse();
        body.GetProperty("features")[0].GetProperty("allowed").GetBoolean().Should().BeFalse();
        body.GetProperty("features")[0].GetProperty("introducedInTrain").GetString().Should().Be("2026.1");
    }

    [Fact]
    public async Task An_active_tenant_sees_its_plan_add_ons_paid_through_date_and_allowed_features()
    {
        var (app, client) = await StartAsync(Config(), new() { [TenantA] = Licence(D(2026, 3, 1), D(2026, 4, 1), connectivity: true, "plus") });
        await using var _ = app;

        var body = await GetAsync(client, TenantA);

        body.GetProperty("state").GetString().Should().Be("active");
        body.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(D(2026, 4, 1));
        body.GetProperty("coveredTrain").GetString().Should().Be("2026.1");
        body.GetProperty("plan").GetProperty("held").GetBoolean().Should().BeTrue();
        body.GetProperty("addOns")[0].GetProperty("held").GetBoolean().Should().BeTrue();
        body.GetProperty("features")[0].GetProperty("allowed").GetBoolean().Should().BeTrue();
        body.GetProperty("connectivity").GetProperty("syncAllowed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_lapsed_tenant_reports_the_lapse_date_the_fallback_train_and_the_denied_feature()
    {
        var (app, client) = await StartAsync(Config(), new() { [TenantA] = Licence(D(2025, 1, 1), D(2026, 1, 1), connectivity: true) });
        await using var _ = app;

        var body = await GetAsync(client, TenantA);

        body.GetProperty("state").GetString().Should().Be("lapsed");
        body.GetProperty("lapse").GetProperty("lapsed").GetBoolean().Should().BeTrue();
        body.GetProperty("lapse").GetProperty("lapsedOn").GetDateTimeOffset().Should().Be(D(2026, 1, 1));
        body.GetProperty("coveredTrain").GetString().Should().Be("2025.1");
        body.GetProperty("coverageNote").GetString().Should().Contain("2025.1").And.Contain("newer releases need an active subscription");
        body.GetProperty("features")[0].GetProperty("allowed").GetBoolean().Should().BeFalse();
        body.GetProperty("connectivity").GetProperty("syncAllowed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_connectivity_only_lapse_keeps_the_plan_active_and_pauses_sync()
    {
        var (app, client) = await StartAsync(Config(), new() { [TenantA] = Licence(D(2026, 3, 1), D(2026, 4, 1), connectivity: false) });
        await using var _ = app;

        var body = await GetAsync(client, TenantA);

        body.GetProperty("state").GetString().Should().Be("active");
        body.GetProperty("features")[0].GetProperty("allowed").GetBoolean().Should().BeTrue();
        body.GetProperty("connectivity").GetProperty("syncAllowed").GetBoolean().Should().BeFalse();
        body.GetProperty("connectivity").GetProperty("reason").GetString().Should().Contain("Add connectivity");
    }

    [Fact]
    public async Task One_tenant_never_sees_another_tenants_subscription()
    {
        var (app, client) = await StartAsync(Config(), new() { [TenantA] = Licence(D(2026, 3, 1), D(2026, 4, 1), connectivity: true, "plus") });
        await using var _ = app;

        var asA = await GetAsync(client, TenantA);
        var asB = await GetAsync(client, TenantB);

        asA.GetProperty("state").GetString().Should().Be("active");
        asB.GetProperty("state").GetString().Should().Be("never");
        asB.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        asB.GetProperty("addOns")[0].GetProperty("held").GetBoolean().Should().BeFalse();
        asB.GetProperty("features")[0].GetProperty("allowed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_response_leaks_no_processor_identifier_price_id_or_secret()
    {
        var (app, client) = await StartAsync(Config(), new() { [TenantA] = Licence(D(2026, 3, 1), D(2026, 4, 1), connectivity: true, "plus") });
        await using var _ = app;
        using var request = new HttpRequestMessage(HttpMethod.Get, BillingStatusEndpoints.StatusRoute);
        request.Headers.Add(TenantHeader, TenantA.ToString());

        var text = await (await client.SendAsync(request)).Content.ReadAsStringAsync();

        text.Should().NotContain("price_").And.NotContain("sk_").And.NotContain("whsec_").And.NotContain("cus_").And.NotContain("sub_");
    }
}
