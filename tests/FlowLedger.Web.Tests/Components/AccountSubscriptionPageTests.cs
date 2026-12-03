using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>ADR 0024 B4: the subscription page for each account state, the hidden-when-disabled default, and the checkout and portal redirects.</summary>
public sealed class AccountSubscriptionPageTests : BunitContext, IAsyncLifetime
{
    private const string Features = """
        [{"key":"tax.estimator","name":"Tax estimate","introducedInTrain":"2026.1","access":"basePlan","addOnId":null,"allowed":%ALLOWED%,"reason":%REASON%}]
        """;

    private static string Status(string state, bool allowed, string? reason, string? paidThrough, string? covered, string note, bool sync, string? syncReason,
        bool lapsed = false, bool connectivityIncluded = false, bool plusHeld = false) => $$"""
        {"state":"{{state}}","plan":{"name":"Base","monthlyPrice":5,"held":{{(state == "active").ToString().ToLowerInvariant()}} },
         "addOns":[{"id":"plus","name":"Plus","monthlyPrice":10,"held":{{plusHeld.ToString().ToLowerInvariant()}} }],
         "connectivity":{"included":{{connectivityIncluded.ToString().ToLowerInvariant()}},"paid":{{sync.ToString().ToLowerInvariant()}},"monthlyMinimum":5,"syncAllowed":{{sync.ToString().ToLowerInvariant()}},"reason":{{Json(syncReason)}} },
         "paidThrough":{{Json(paidThrough)}},"appReleaseTrain":"2026.2","coveredTrain":{{Json(covered)}},"coverageNote":{{Json(note)}},
         "features":{{Features.Replace("%ALLOWED%", allowed.ToString().ToLowerInvariant()).Replace("%REASON%", Json(reason))}},
         "lapse":{"lapsed":{{lapsed.ToString().ToLowerInvariant()}},"lapsedOn":{{Json(lapsed ? paidThrough : null)}},"dataNote":"Your data stays yours and export is always available, whatever your subscription status."} }
        """;

    private static string Json(string? value) => value is null ? "null" : "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private sealed class Handler(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var (code, body) = respond(request);
            return new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private Handler Arrange(Func<HttpRequestMessage, (HttpStatusCode, string)> respond, bool billingEnabled = true, bool multiUser = false)
    {
        var handler = new Handler(respond);
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddSingleton(new FlowLedger.Web.Auth.OidcOptions { Authority = multiUser ? "https://idp.example.test" : null, ClientId = multiUser ? "flowledger" : null });
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(billingEnabled ? new Dictionary<string, string?> { ["Billing:Mode"] = "Enabled" } : [])
            .Build());
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization();
        return handler;
    }

    private static (HttpStatusCode, string) Ok(string body) => (HttpStatusCode.OK, body);

    [Fact]
    public void When_billing_is_off_the_page_is_inert_and_never_calls_the_api()
    {
        var handler = Arrange(_ => Ok("null"), billingEnabled: false);

        var cut = Render<AccountSubscriptionPage>();

        cut.Find("[data-testid=subscription-disabled]").TextContent.Should().Contain("not turned on");
        cut.FindAll("h1").Should().ContainSingle();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void An_active_subscription_shows_paid_through_features_and_the_manage_buttons_but_no_subscribe_button()
    {
        Arrange(_ => Ok(Status("active", true, null, "2026-12-01T00:00:00+00:00", "2026.2", "Your subscription is active, so every feature up to release 2026.2 is included.", true, null)));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-state-active]"));
        cut.Find("[data-testid=subscription-state-active]").TextContent.Should().Contain("paid through").And.Contain("2026");
        cut.Find("[data-testid=subscription-feature]").TextContent.Should().Contain("Tax estimate").And.Contain("2026.1").And.Contain("Allowed");
        cut.FindAll("[data-testid=subscription-subscribe]").Should().BeEmpty();
        cut.Find("[data-testid=subscription-change]").TextContent.Should().Contain("Change plan");
        cut.Find("[data-testid=subscription-manage]").TextContent.Should().Contain("Manage billing");
        cut.FindAll("h1").Should().ContainSingle();
    }

    [Fact]
    public void A_never_subscribed_account_sees_the_free_message_denied_features_and_a_subscribe_button()
    {
        Arrange(_ => Ok(Status("never", false, "Needs a subscription.", null, null, "Free features always work. Subscribe to unlock paid features and bank connectivity.", false, "Linking and syncing a bank needs a subscription.")));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-state-never]"));
        cut.Find("[data-testid=subscription-feature]").TextContent.Should().Contain("Not available").And.Contain("Needs a subscription.");
        cut.Find("[data-testid=subscription-connectivity-reason]").TextContent.Should().Contain("needs a subscription");
        cut.Find("[data-testid=subscription-subscribe]").TextContent.Should().Contain("Subscribe");
        cut.FindAll("[data-testid=subscription-manage]").Should().BeEmpty();
    }

    [Fact]
    public void A_lapsed_account_is_told_what_it_keeps_that_data_stays_its_own_and_where_to_export()
    {
        Arrange(_ => Ok(Status("lapsed", false, "Introduced in release 2026.1, newer than your lapsed licence covers.", "2026-01-01T00:00:00+00:00", "2025.2",
            "Your licence covers features up to release 2025.2; newer releases need an active subscription.", false, "Bank sync is paused while your subscription is not active. Your existing data is untouched.", lapsed: true)));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-state-lapsed]"));
        cut.Find("[data-testid=subscription-state-lapsed]").TextContent.Should().Contain("ended on").And.Contain("up to release 2025.2").And.Contain("Bank sync is paused");
        cut.Find("[data-testid=subscription-data-note]").TextContent.Should().Contain("data stays yours").And.Contain("export is always available");
        cut.Find("[data-testid=subscription-export-link]").GetAttribute("href").Should().Be("data");
        cut.Find("[data-testid=subscription-subscribe]").TextContent.Should().Contain("Subscribe again");
    }

    [Fact]
    public void A_non_household_member_is_pointed_at_the_owner_instead_of_a_page_they_cannot_open()
    {
        Arrange(_ => Ok(Status("lapsed", false, "x", "2026-01-01T00:00:00+00:00", "2025.2", "n", false, "r", lapsed: true)), multiUser: true);

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-data-note]"));
        cut.FindAll("[data-testid=subscription-export-link]").Should().BeEmpty();
        cut.Find("[data-testid=subscription-data-note]").TextContent.Should().Contain("household owner");
    }

    [Fact]
    public void A_connectivity_only_lapse_shows_the_plan_active_and_sync_paused_with_the_reason()
    {
        Arrange(_ => Ok(Status("active", true, null, "2026-12-01T00:00:00+00:00", "2026.2", "n", false, "Your subscription does not include bank connectivity. Add connectivity to link banks and sync.")));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-connectivity]"));
        cut.Find("[data-testid=subscription-connectivity]").TextContent.Should().Contain("paused").And.Contain("Add connectivity");
        cut.Find("[data-testid=subscription-change]").TextContent.Should().Contain("add connectivity");
    }

    [Fact]
    public void Subscribe_posts_the_chosen_add_ons_and_connectivity_to_checkout()
    {
        var handler = Arrange(r => r.Method == HttpMethod.Post
            ? Ok("""{"url":"https://checkout.stripe.test/c/pay_1"}""")
            : Ok(Status("never", false, "Needs a subscription.", null, null, "n", false, "r")));
        var cut = Render<AccountSubscriptionPage>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-subscribe]"));

        cut.Find("[data-testid=subscription-subscribe]").Click();

        cut.WaitForAssertion(() => handler.Requests.Should().Contain(x => x.Path == "/api/billing/checkout"));
        handler.Requests.Single(x => x.Path == "/api/billing/checkout").Body.Should().Contain("\"includeConnectivity\":true");
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().Be("https://checkout.stripe.test/c/pay_1");
    }

    [Fact]
    public void Manage_billing_opens_the_portal_and_redirects()
    {
        var handler = Arrange(r => r.Method == HttpMethod.Post
            ? Ok("""{"url":"https://billing.stripe.test/p/session_1"}""")
            : Ok(Status("active", true, null, "2026-12-01T00:00:00+00:00", "2026.2", "n", true, null)));
        var cut = Render<AccountSubscriptionPage>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-manage]"));

        cut.Find("[data-testid=subscription-manage]").Click();

        cut.WaitForAssertion(() => handler.Requests.Should().Contain(x => x.Path == "/api/billing/portal"));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().Be("https://billing.stripe.test/p/session_1");
    }

    [Fact]
    public void A_redirect_that_is_not_https_is_refused()
    {
        Arrange(r => r.Method == HttpMethod.Post
            ? Ok("""{"url":"http://evil.example.test/pay"}""")
            : Ok(Status("never", false, "r", null, null, "n", false, "r")));
        var cut = Render<AccountSubscriptionPage>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-subscribe]"));

        cut.Find("[data-testid=subscription-subscribe]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-error]").TextContent.Should().Contain("not recognised"));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().NotContain("evil");
    }

    [Fact]
    public void Checkout_conflict_for_an_existing_subscription_falls_back_to_the_portal()
    {
        var handler = Arrange(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/billing/checkout" => (HttpStatusCode.Conflict, """{"title":"Already subscribed"}"""),
            "/api/billing/portal" => Ok("""{"url":"https://billing.stripe.test/p/session_2"}"""),
            _ => Ok(Status("lapsed", false, "r", "2026-01-01T00:00:00+00:00", "2025.2", "n", false, "r", lapsed: true)),
        });
        var cut = Render<AccountSubscriptionPage>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-subscribe]"));

        cut.Find("[data-testid=subscription-subscribe]").Click();

        cut.WaitForAssertion(() => handler.Requests.Should().Contain(x => x.Path == "/api/billing/portal"));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().Be("https://billing.stripe.test/p/session_2");
    }

    [Fact]
    public void A_payment_processor_outage_shows_a_friendly_error_and_keeps_the_page_usable()
    {
        Arrange(r => r.Method == HttpMethod.Post
            ? (HttpStatusCode.BadGateway, """{"title":"Payment processor unavailable"}""")
            : Ok(Status("never", false, "r", null, null, "n", false, "r")));
        var cut = Render<AccountSubscriptionPage>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-subscribe]"));

        cut.Find("[data-testid=subscription-subscribe]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-error]").TextContent.Should().Contain("not reachable"));
        cut.Find("[data-testid=subscription-subscribe]").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void A_failing_status_call_shows_an_error_with_a_retry()
    {
        Arrange(_ => (HttpStatusCode.InternalServerError, "{}"));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-unavailable]"));
        cut.FindAll("h1").Should().ContainSingle();
    }

    [Fact]
    public void The_page_uses_no_inline_styles()
    {
        Arrange(_ => Ok(Status("never", false, "Needs a subscription.", null, null, "n", false, "r")));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-subscribe]"));
        cut.FindAll("[style]").Where(e => !e.ClassList.Any(c => c.StartsWith("mud-", StringComparison.Ordinal))).Should().BeEmpty();
    }

    [Fact]
    public void A_paused_sync_reason_from_the_sync_status_is_shown_in_the_connectivity_block()
    {
        Arrange(r => r.RequestUri!.AbsolutePath == "/api/sync/status"
            ? Ok("""{"lastSyncedAt":null,"minIntervalMinutes":60,"provider":"Quiltt","paused":true,"pausedReason":"paused: connectivity subscription inactive"}""")
            : Ok(Status("lapsed", false, "r", "2026-01-01T00:00:00+00:00", "2025.2", "n", false, "r", lapsed: true)));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-sync-paused]").TextContent.Should().Contain("connectivity subscription inactive"));
    }

    private const string Margin = """
        {"generatedAt":"2026-03-15T12:00:00+00:00","months":[{"month":"2026-02","payingTenants":3,"activeUsers":2,"revenue":35,"providerCost":100,"margin":-65,"marginRatio":-1.857,"providers":[]}]}
        """;

    [Fact]
    public void The_household_operator_sees_the_read_only_margin_report()
    {
        Arrange(r => r.RequestUri!.AbsolutePath == "/api/billing/margin"
            ? Ok(Margin)
            : Ok(Status("active", true, null, "2026-12-01T00:00:00+00:00", "2026.2", "n", true, null)));

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-margin]"));
        cut.Find("[data-testid=subscription-margin-row]").TextContent.Should().Contain("2026-02").And.Contain("$35.00");
    }

    [Fact]
    public void A_non_household_member_never_requests_or_sees_the_margin_report()
    {
        var handler = Arrange(r => r.RequestUri!.AbsolutePath == "/api/billing/margin"
            ? Ok(Margin)
            : Ok(Status("active", true, null, "2026-12-01T00:00:00+00:00", "2026.2", "n", true, null)), multiUser: true);

        var cut = Render<AccountSubscriptionPage>();

        cut.WaitForAssertion(() => cut.Find("[data-testid=subscription-state-active]"));
        cut.FindAll("[data-testid=subscription-margin]").Should().BeEmpty();
        handler.Requests.Should().NotContain(x => x.Path == "/api/billing/margin");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
