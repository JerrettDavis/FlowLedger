using System.Net;
using FlowLedger.Api.Endpoints;
using FlowLedger.Application.Features.Billing;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>ADR 0024 B1: [RequiresFeature] groups are untouched while Billing:Mode=Disabled and fail closed once billing is Enabled.</summary>
public sealed class FeatureGatingTests
{
    [RequiresFeature("tax.estimator")]
    private static class GatedHost;

    private static class UngatedHost;

    [RequiresFeature("not.in.the.catalogue")]
    private static class UnknownKeyHost;

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedLicence(LicenceRecord? licence) : ILicenceProvider
    {
        public LicenceRecord? Current() => licence;
    }

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static BillingOptions EnabledOptions() => new()
    {
        Mode = BillingMode.Enabled,
        AppReleaseTrain = "2026.1",
        Trains = [new TrainReleaseOptions { Train = "2026.1", ReleasedOn = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) }],
        BasePlan = new PlanOptions { Name = "Base", MonthlyPrice = 5m, Features = ["tax.estimator"] },
        Licence = new LicenceBillingOptions { AccrualMode = LicenceAccrualMode.Monthly, MonthsPerTrain = 12 },
    };

    private static async Task<HttpClient> ClientAsync(BillingOptions options, LicenceRecord? licence)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IEntitlementService>(new EntitlementService(options, new FixedLicence(licence), new FixedTime(Now)));

        var app = builder.Build();
        app.MapGroup("/gated").RequireFeatureOf(typeof(GatedHost)).MapGet("/ping", () => Results.Ok("pong"));
        await app.StartAsync();
        return app.GetTestClient();
    }

    private static LicenceRecord ActiveLicence() =>
        new([new PaidPeriod(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero))], [], false);

    [Fact]
    public async Task While_billing_is_Disabled_a_gated_group_behaves_exactly_as_ungated()
    {
        var client = await ClientAsync(new BillingOptions(), licence: null);

        var response = await client.GetAsync("/gated/ping");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Enabled_billing_denies_a_gated_group_with_403_and_the_feature_key_when_there_is_no_licence()
    {
        var client = await ClientAsync(EnabledOptions(), licence: null);

        var response = await client.GetAsync("/gated/ping");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("tax.estimator");
    }

    [Fact]
    public async Task Enabled_billing_admits_a_tenant_with_an_active_licence()
    {
        var client = await ClientAsync(EnabledOptions(), ActiveLicence());

        (await client.GetAsync("/gated/ping")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void Mapping_a_class_without_the_attribute_fails_at_startup()
    {
        var app = WebApplication.CreateBuilder().Build();
        var act = () => app.MapGroup("/x").RequireFeatureOf(typeof(UngatedHost));

        act.Should().Throw<InvalidOperationException>().WithMessage("*no [RequiresFeature]*");
    }

    [Fact]
    public void Mapping_a_class_whose_key_is_not_in_the_catalogue_fails_at_startup()
    {
        var app = WebApplication.CreateBuilder().Build();
        var act = () => app.MapGroup("/x").RequireFeatureOf(typeof(UnknownKeyHost));

        act.Should().Throw<InvalidOperationException>().WithMessage("*not a key in the feature catalogue*");
    }

    [Fact]
    public void The_tax_endpoints_are_gated_by_the_tax_estimator_feature()
    {
        var attribute = typeof(TaxEndpoints).GetCustomAttributes(typeof(RequiresFeatureAttribute), inherit: false);

        attribute.Should().ContainSingle().Which.Should().BeOfType<RequiresFeatureAttribute>()
            .Which.FeatureKey.Should().Be("tax.estimator");
    }

    // ── configuration ────────────────────────────────────────────────────────

    private static ServiceProvider Provider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddFlowLedgerBilling(configuration);
        return services.BuildServiceProvider();
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FlowLedger.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir!.FullName, .. parts]);
    }

    [Fact]
    public void Without_a_Billing_section_the_install_is_Disabled_and_every_feature_is_on()
    {
        var provider = Provider(new ConfigurationBuilder().Build());

        provider.GetRequiredService<IOptions<BillingOptions>>().Value.Mode.Should().Be(BillingMode.Disabled);
        var entitlements = provider.GetRequiredService<IEntitlementService>();
        entitlements.Enabled.Should().BeFalse();
        entitlements.Allows(FeatureCatalogue.TaxEstimator, entitlements.AppReleaseTrain).Should().BeTrue();
    }

    [Fact]
    public void The_shipped_appsettings_bind_the_documented_prices_and_default_to_Disabled()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(RepoFile("src", "FlowLedger.Api", "appsettings.json")).Build();
        var options = Provider(configuration).GetRequiredService<IOptions<BillingOptions>>().Value;

        options.Mode.Should().Be(BillingMode.Disabled);
        options.BasePlan.MonthlyPrice.Should().Be(5m);
        options.AddOns.Select(a => (a.Id, a.MonthlyPrice)).Should().Equal(("tax", 5m));
        options.Packages.Select(p => (p.Id, p.MonthlyPrice, p.Standalone)).Should().Equal(("business", 10m, false), ("premium", 8m, true));
        options.Connectivity.MonthlyMinimum.Should().Be(5m);
        options.Connectivity.Included.Should().BeTrue("the base package includes connectivity");
        options.Connectivity.Standalone.Should().BeFalse("connectivity is included in the $5 base plan and is not a separate line item (#309)");
        options.BasePlan.Features.Should().NotContain("tax.estimator", "tax is not part of the base package");
        options.AddOns.Single().Features.Should().Equal("tax.estimator");
        options.Stripe.AutomaticTax.Should().BeTrue("Stripe Tax is the sales-tax decision (#309)");
        options.Licence.AccrualMode.Should().Be(LicenceAccrualMode.Monthly, "one release train per 12 whole paid months is the owner decision (#309)");
        options.Licence.MonthsPerTrain.Should().Be(12);
        options.ProviderCostPlans.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ProviderCostPlanOptions { Name = "Quiltt", MonthlyBase = 100m, IncludedActiveUsers = 50, PerAdditionalUser = 2m });
    }

    [Fact]
    public void The_shipped_values_are_a_valid_Enabled_configuration_once_the_mode_is_switched_on_and_Stripe_is_configured()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoFile("src", "FlowLedger.Api", "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Billing:Mode"] = "Enabled",
                ["Billing:Licence:AccrualMode"] = "Monthly",
                ["TenantProtection:Directory"] = "true",
                ["Billing:Stripe:SecretKey"] = "sk_test_x",
                ["Billing:Stripe:WebhookSecret"] = "whsec_x",
                ["Billing:Stripe:SuccessUrl"] = "https://flow.example.test/ok",
                ["Billing:Stripe:CancelUrl"] = "https://flow.example.test/cancel",
                ["Billing:Stripe:PortalReturnUrl"] = "https://flow.example.test/settings",
                ["Billing:BasePlan:PriceId"] = "price_base",
                ["Billing:AddOns:0:PriceId"] = "price_tax",
                ["Billing:Packages:0:PriceId"] = "price_business",
                ["Billing:Packages:1:PriceId"] = "price_premium",
                ["Billing:Connectivity:PriceId"] = "price_conn",
            })
            .Build();

        var options = Provider(configuration).GetRequiredService<IOptions<BillingOptions>>().Value;

        options.Mode.Should().Be(BillingMode.Enabled);
        options.Licence.AccrualMode.Should().Be(LicenceAccrualMode.Monthly);
        BillingOptionsValidator.Validate(options).Should().BeEmpty("the shipped catalogue plus Price ids and Stripe settings is a complete configuration");
    }

    [Fact]
    public void The_shipped_catalogue_with_billing_Disabled_allows_every_feature_and_provider_sync_exactly_as_before()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(RepoFile("src", "FlowLedger.Api", "appsettings.json")).Build();
        var provider = Provider(configuration);

        var entitlements = provider.GetRequiredService<IEntitlementService>();
        entitlements.Enabled.Should().BeFalse();
        foreach (var feature in FeatureCatalogue.All)
        {
            entitlements.Allows(feature.Key, entitlements.AppReleaseTrain).Should().BeTrue(feature.Key.Value);
        }

        entitlements.Allows(FeatureKey.From("never.heard.of.it"), entitlements.AppReleaseTrain).Should().BeTrue();
        entitlements.AllowsProviderSync().Should().BeTrue();
        new OpenProviderSyncGate().Allows(Guid.NewGuid()).Should().BeTrue();
    }

    [Fact]
    public void An_inconsistent_Enabled_configuration_refuses_to_start()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Mode"] = "Enabled" })
            .Build();

        var act = () => Provider(configuration).GetRequiredService<IOptions<BillingOptions>>().Value;

        act.Should().Throw<InvalidOperationException>().WithMessage("*Billing:Trains*");
    }
}
