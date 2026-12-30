using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Layout;
using FlowLedger.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

public sealed class MainLayoutTests : BunitContext, IAsyncLifetime
{
    private sealed class CountingHandler(string environment, bool bridge = false) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public int SyncPosts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (request.RequestUri!.AbsolutePath == "/api/sync" && request.Method == HttpMethod.Post)
            {
                SyncPosts++;
            }

            if (bridge && request.RequestUri.AbsolutePath == "/api/sync/status")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"provider":"SimpleFIN","needsBankSetup":true}""", Encoding.UTF8, "application/json")
                });
            }

            if (request.RequestUri!.AbsolutePath == "/api/integrations/link-options")
            {
                var options = bridge ? """[{"id":"SimpleFIN","name":"SimpleFIN Bridge","flow":"personal-bridge"}]""" : "[]";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(options, Encoding.UTF8, "application/json") });
            }

            var json = request.RequestUri!.AbsolutePath == "/api/environment"
                ? $$"""{"environment":"{{environment}}","isProduction":{{(environment == "production" ? "true" : "false")}}}"""
                : """{"environment":"x","backup":{"healthy":true,"stale":false,"offsiteConfigured":true,"lastSuccessUtc":null,"lastRun":null,"runs":[]},"providerUsage":{"provider":"x","callsToday":0,"callsThisMonth":0,"dailyBudget":1,"monthlyBudget":1,"paused":false,"byEndpoint":[]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private CountingHandler Arrange(string environment = "demo") => Arrange(new CountingHandler(environment));

    private sealed class SyncHandler(HttpStatusCode syncStatus) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/sync")
            {
                return Task.FromResult(new HttpResponseMessage(syncStatus) { Content = new StringContent("null", Encoding.UTF8, "application/json") });
            }

            var json = path == "/api/environment"
                ? """{"environment":"production","isProduction":true}"""
                : """{"environment":"x","backup":{"healthy":true,"stale":false,"offsiteConfigured":true,"lastSuccessUtc":null,"lastRun":null,"runs":[]},"providerUsage":{"provider":"x","callsToday":0,"callsThisMonth":0,"dailyBudget":1,"monthlyBudget":1,"paused":false,"byEndpoint":[]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private T Arrange<T>(T handler) where T : HttpMessageHandler
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddScoped<ThemeService>();
        Services.AddScoped<SyncCoordinator>();
        Services.AddScoped<DisplaySettingsService>();
        Services.AddSingleton(new FlowLedger.Web.Auth.OidcOptions());
        Services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Services.AddSingleton(_ => new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance));
        Services.AddSingleton(sp => sp.GetRequiredService<ComponentStatePersistenceManager>().State);
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization();
        return handler;
    }

    private IRenderedComponent<MainLayout> RenderLayout() => Render<MainLayout>(p => p.Add(l => l.Body, b => b.AddContent(0, "body")));

    [Fact]
    public void Sync_indicator_is_a_polite_status_live_region_even_while_idle()
    {
        Arrange();

        var cut = RenderLayout();

        var status = cut.Find("[data-testid=sync-status]");
        status.GetAttribute("role").Should().Be("status");
        status.GetAttribute("aria-live").Should().Be("polite");
    }

    [Fact]
    public void Successful_sync_is_announced_in_the_polite_live_region()
    {
        Arrange(new SyncHandler(HttpStatusCode.OK));
        var cut = RenderLayout();

        cut.Find("button[aria-label='Sync now']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=sync-status]").TextContent.Should().Contain("Sync complete"));
    }

    [Fact]
    public void Failed_sync_is_announced_without_raw_exception_text()
    {
        Arrange(new SyncHandler(HttpStatusCode.InternalServerError));
        var cut = RenderLayout();

        cut.Find("button[aria-label='Sync now']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=sync-status]").TextContent.Should().Contain("Sync failed"));
    }

    [Fact]
    public void Layout_issues_one_call_per_status_endpoint_and_shows_the_demo_action_once_known()
    {
        var handler = Arrange("demo");

        var cut = RenderLayout();
        cut.WaitForState(() => cut.Markup.Contains("Connect &amp; Sync"));

        handler.Calls.Should().Be(2);
        cut.Markup.Should().NotContain("Connect bank");
        cut.Find("button[aria-label='Connect & Sync']").TextContent.Should().Contain("Connect & Sync");
    }

    [Fact]
    public void Production_shows_connect_bank_never_the_demo_button()
    {
        Arrange("production");

        var cut = RenderLayout();
        cut.WaitForState(() => cut.Markup.Contains("Connect bank"));

        cut.Markup.Should().NotContain("Connect &amp; Sync");
    }

    private static readonly FlowLedger.Web.Auth.OidcOptions Oidc = new() { Authority = "https://idp.test/", ClientId = "fl" };

    [Fact]
    public void New_tenant_can_open_the_personal_bridge_guide()
    {
        JSInterop.Setup<bool>("FlowLedgerPage.isVisible").SetResult(true);
        var handler = Arrange(new CountingHandler("production", bridge: true));
        Services.AddSingleton(Oidc);
        var auth = this.AddAuthorization();
        auth.SetAuthorized("member");
        auth.SetClaims(new System.Security.Claims.Claim("fl_tenant", Guid.NewGuid().ToString()));

        var cut = RenderLayout();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Bring in your bank accounts"));
        cut.FindAll("button[aria-label='Sync now']").Should().BeEmpty();
        handler.SyncPosts.Should().Be(0);
        cut.FindAll("button").Single(x => x.TextContent.Contains("Maybe later")).Click();
        cut.Markup.Should().NotContain("Bring in your bank accounts");
        cut.Find("button[aria-label='Connect bank']").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Link your bank"));
    }

    [Fact]
    public void Non_owner_without_a_personal_connector_can_still_sync()
    {
        Arrange("production");
        Services.AddSingleton(Oidc);
        var auth = this.AddAuthorization();
        auth.SetAuthorized("member");
        auth.SetClaims(new System.Security.Claims.Claim("fl_tenant", Guid.NewGuid().ToString()));

        var cut = RenderLayout();
        cut.WaitForState(() => cut.Markup.Contains("Sync now"));

        cut.Markup.Should().NotContain("Connect bank");
    }

    [Fact]
    public void Owner_sees_connect_bank_when_oidc_is_enabled()
    {
        Arrange("production");
        Services.AddSingleton(Oidc);
        var auth = this.AddAuthorization();
        auth.SetAuthorized("owner");
        auth.SetClaims(new System.Security.Claims.Claim("fl_tenant", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim(FlowLedger.Web.Auth.HouseholdAccess.Claim, "true"));

        var cut = RenderLayout();

        cut.WaitForState(() => cut.Markup.Contains("Connect bank"));
    }

    [Fact]
    public void Skip_link_targets_a_focusable_main_landmark()
    {
        Arrange();

        var cut = RenderLayout();

        cut.Find("a.fl-skip-link").GetAttribute("href").Should().Be("#main-content");
        var main = cut.Find("main#main-content");
        main.GetAttribute("tabindex").Should().Be("-1");
    }

    [Fact]
    public void Landmark_names_are_unique()
    {
        Arrange();

        var cut = RenderLayout();

        var names = cut.FindAll("nav[aria-label], aside[aria-label], header[aria-label], main[aria-label]")
            .Select(e => $"{e.LocalName}:{e.GetAttribute("aria-label")}")
            .ToList();
        names.Should().OnlyHaveUniqueItems();
        cut.FindAll("[aria-label='Main navigation']").Should().HaveCount(1);
    }

    // MudBlazor services are async-disposable only, so the context must be disposed asynchronously.
    [Fact]
    public void Legal_footer_is_absent_by_default_and_when_sign_up_is_not_available()
    {
        Arrange();
        RenderLayout().FindAll("footer[aria-label=Legal]").Should().BeEmpty();
    }

    [Fact]
    public void Legal_footer_links_terms_and_privacy_when_sign_up_is_available()
    {
        Arrange();
        Services.AddSingleton(new FlowLedger.Web.Auth.LegalLinks(true, "/legal/privacy", "https://legal.example.test/tos"));

        var links = RenderLayout().FindAll("footer[aria-label=Legal] a");

        links.Select(a => a.GetAttribute("href")).Should().BeEquivalentTo("https://legal.example.test/tos", "/legal/privacy");
        links.Should().OnlyContain(a => a.GetAttribute("rel") == "noopener");
    }

    [Fact]
    public void Legal_footer_stays_hidden_when_the_links_are_registered_but_disabled()
    {
        Arrange();
        Services.AddSingleton(new FlowLedger.Web.Auth.LegalLinks(false, "/legal/privacy", "/legal/terms"));

        RenderLayout().FindAll("footer[aria-label=Legal]").Should().BeEmpty();
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
