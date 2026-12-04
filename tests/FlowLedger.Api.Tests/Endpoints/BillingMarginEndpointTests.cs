using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FlowLedger.Api.Auth;
using FlowLedger.Api.Endpoints;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// ADR 0024 B3: the operator margin endpoint is household-owner only, read-only, and every figure comes from stored data and configuration.
/// A fake data source stands in for the directory store; the real authorization policy and handler guard the route.
/// </summary>
public sealed class BillingMarginEndpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "operator")], "Test")), ApiKeyAuthenticationHandler.SchemeName)));
    }

    private sealed class FixedTenant : FlowLedger.SharedKernel.ITenantContext
    {
        public Guid TenantId { get; } = Guid.NewGuid();

        public Guid UserId { get; } = Guid.NewGuid();
    }

    private sealed class Household(bool isHousehold) : IHouseholdTenantAccess
    {
        public bool IsHouseholdTenant => isHousehold;
    }

    private sealed class FakeData : IMarginDataSource
    {
        public Task<IReadOnlyList<ProviderMonthUsage>> ReadUsageAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderMonthUsage>>(from <= new DateOnly(2026, 3, 1) && new DateOnly(2026, 3, 1) <= to ? [new ProviderMonthUsage(new DateOnly(2026, 3, 1), "quiltt", 51)] : []);

        public Task<IReadOnlyDictionary<DateOnly, int>> ReadActiveTenantsAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<DateOnly, int>>(new Dictionary<DateOnly, int> { [new DateOnly(2026, 3, 1)] = 51 });

        public Task<IReadOnlyList<PaidTenantPeriod>> ReadPaidPeriodsAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PaidTenantPeriod>>([.. Enumerable.Range(0, 51).Select(_ => new PaidTenantPeriod(Guid.NewGuid(), new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), []))]);
    }

    private sealed class UnusedStore : IBillingStore
    {
        public Task<string?> FindCustomerAsync(Guid tenant, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> CustomerIdempotencyKeyAsync(Guid tenant, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> SaveCustomerAsync(Guid tenant, string customerId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasActiveSubscriptionAsync(Guid tenant, CancellationToken ct) => throw new NotSupportedException();

        public Task<BillingApplyOutcome> ApplyAsync(BillingWebhookEvent evt, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class UnusedProvider : IBillingProvider
    {
        public Task<string> CreateCustomerAsync(string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();

        public Task<Uri> CreateCheckoutSessionAsync(string customerId, IReadOnlyList<CheckoutLine> lines, CancellationToken ct) => throw new NotSupportedException();

        public Task<Uri> CreatePortalSessionAsync(string customerId, CancellationToken ct) => throw new NotSupportedException();

        public BillingWebhookEvent VerifyWebhook(ReadOnlySpan<byte> body, string? signatureHeader) => throw new NotSupportedException();
    }

    private sealed class UnusedTelemetry : IWebhookTelemetry
    {
        public void Record(ConnectorId connector, string outcome)
        {
        }
    }

    private static BillingOptions Options() => new()
    {
        Mode = BillingMode.Enabled,
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m, PriceId = "price_base" },
        Connectivity = new() { MonthlyMinimum = 5m, Included = false, PriceId = "price_conn" },
        ProviderCostPlans = [new() { Name = "Quiltt", MonthlyBase = 100m, IncludedActiveUsers = 50, PerAdditionalUser = 2m }],
    };

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(bool household)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var options = Options();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        builder.Services.AddSingleton<TimeProvider>(new FixedTime(Now));
        builder.Services.AddSingleton(new ConnectivityMarginService(options, new FakeData(), new FixedTime(Now)));
        builder.Services.AddSingleton<IHouseholdTenantAccess>(new Household(household));
        // The other billing routes are mapped too, so their dependencies must resolve as services (they are never called here).
        builder.Services.AddSingleton(new BillingCatalogue(options));
        builder.Services.AddSingleton<IBillingStore>(new UnusedStore());
        builder.Services.AddSingleton<IBillingProvider>(new UnusedProvider());
        builder.Services.AddSingleton<IWebhookTelemetry>(new UnusedTelemetry());
        builder.Services.AddSingleton(new WebhookAbuseLimiter(invalidPerIpPerMinute: 3, verifiedPerProviderPerMinute: 100));
        builder.Services.AddSingleton<FlowLedger.SharedKernel.ITenantContext>(new FixedTenant());
        builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, SignedIn>(ApiKeyAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy(HouseholdPolicy.Name, HouseholdPolicy.Build()));
        builder.Services.AddScoped<IAuthorizationHandler, HouseholdOperatorHandler>();
        // The Household policy also carries the tenant-role requirement (#353); roles are off here, so its handler lets the request through.
        builder.Services.AddSingleton(new FlowLedger.Application.Features.Users.TenantRolesOptions(false));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<TenantRoleAccessor>();
        builder.Services.AddScoped<IAuthorizationHandler, TenantRoleHandler>();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, HouseholdAuthorizationResultHandler>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBillingEndpoints();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    [Fact]
    public async Task The_household_operator_gets_the_report_with_the_configured_math()
    {
        var (app, client) = await StartAsync(household: true);
        await using var _ = app;

        var response = await client.GetAsync("/api/billing/margin?from=2026-03&to=2026-03");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var month = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("months").EnumerateArray().Single();
        month.GetProperty("month").GetString().Should().Be("2026-03");
        month.GetProperty("activeUsers").GetInt32().Should().Be(51);
        month.GetProperty("revenue").GetDecimal().Should().Be(51 * 10m);
        month.GetProperty("providerCost").GetDecimal().Should().Be(102m);
        month.GetProperty("margin").GetDecimal().Should().Be(408m);
        var provider = month.GetProperty("providers").EnumerateArray().Single();
        provider.GetProperty("provider").GetString().Should().Be("quiltt");
        provider.GetProperty("breakEvenActiveUsers").GetInt32().Should().Be(10);
    }

    [Fact]
    public async Task Another_tenant_is_forbidden_and_no_figures_are_computed()
    {
        var (app, client) = await StartAsync(household: false);
        await using var _ = app;

        var response = await client.GetAsync("/api/billing/margin");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("revenue");
    }

    [Theory]
    [InlineData("from=2026-13")]
    [InlineData("to=garbage")]
    [InlineData("from=2026-04&to=2026-03")]
    [InlineData("from=2020-01&to=2026-03")]
    public async Task A_bad_month_or_range_is_a_400(string query)
    {
        var (app, client) = await StartAsync(household: true);
        await using var _ = app;

        (await client.GetAsync("/api/billing/margin?" + query)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task While_billing_is_Disabled_the_margin_route_is_not_mapped()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new BillingOptions { Mode = BillingMode.Disabled }));
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, SignedIn>("Test", _ => { });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBillingEndpoints();
        await app.StartAsync();

        (await app.GetTestClient().GetAsync("/api/billing/margin")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
