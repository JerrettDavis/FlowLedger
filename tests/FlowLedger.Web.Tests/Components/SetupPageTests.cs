using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>The operator setup wizard page (#297): operator-only, resumes at the first unfinished step, shows exact URIs with copy buttons, never shows a secret.</summary>
public sealed class SetupPageTests : BunitContext, IAsyncLifetime
{
    private const string FakeSecret = "sk_test_FAKE_not_a_real_key_0001";

    private sealed class Handler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = [];

        public string Overview { get; set; } = SetupJson.Overview();

        public string? StepReply { get; set; }

        public string? GenerateReply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path, body));
            var reply = path switch
            {
                "/api/setup" => Overview,
                var p when p.EndsWith("/generate", StringComparison.Ordinal) => GenerateReply ?? "{}",
                var p when p.EndsWith("/verify", StringComparison.Ordinal) => StepReply ?? "{}",
                _ => StepReply ?? "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>JSON as the API sends it (the page reads DTO classes, so tests never construct them by position).</summary>
    private static class SetupJson
    {
        public static string Field(string key, string label, string kind, string env, bool isSet = false, string? value = null, bool locked = false, string applies = "environment", string[]? choices = null) =>
            $$"""{"key":"{{key}}","label":"{{label}}","kind":"{{kind}}","configKey":"{{env.Replace("__", ":")}}","environmentName":"{{env}}","required":true,"help":null,"choices":{{(choices is null ? "null" : "[" + string.Join(",", choices.Select(c => $"\"{c}\"")) + "]")}},"placeholder":null,"value":{{(value is null ? "null" : $"\"{value}\"")}},"isSet":{{isSet.ToString().ToLowerInvariant()}},"source":"{{(locked ? "environment" : isSet ? "wizard" : "none")}}","locked":{{locked.ToString().ToLowerInvariant()}},"applies":"{{applies}}"}""";

        public static string Step(string id, string title, string group, string status = "NotStarted", string kind = "Standard", bool optional = false, string fields = "", string displays = "", string links = "", string keys = "", string? mode = null, string requires = "") =>
            $$"""{"id":"{{id}}","title":"{{title}}","group":"{{group}}","summary":"{{title}} summary","help":["Help line for {{id}}"],"kind":"{{kind}}","optional":{{optional.ToString().ToLowerInvariant()}},"requires":[{{requires}}],"blocked":false,"status":"{{status}}","lastVerifiedUtc":null,"message":null,"updatedUtc":null,"restartRequired":false,"fields":[{{fields}}],"links":[{{links}}],"displays":[{{displays}}],"mode":{{(mode is null ? "null" : $"\"{mode}\"")}},"liveConfirmed":false,"keys":[{{keys}}]}""";

        public static string Overview(string? stripeFields = null, string? extraSteps = null) =>
            $$"""
            {"steps":[
              {{Step("public-base-url", "Public address", "Foundation", "Verified", fields: Field("url", "Public base URL", "Text", "Signup__PublicBaseUrl", true, "https://flow.example.test"))}},
              {{Step("social-google", "Google sign-in", "Sign-up", optional: true,
                  fields: Field("client-id", "Client id", "Text", "Auth__External__Google__ClientId") + "," + Field("client-secret", "Client secret", "Secret", "Auth__External__Google__ClientSecret"),
                  displays: """{"label":"Redirect URI to register","value":"https://flow.example.test/signin-google","help":"Register exactly this URI."}""",
                  links: """{"label":"Google Cloud console: credentials","url":"https://console.cloud.google.com/apis/credentials"}""")}},
              {{Step("stripe", "Stripe billing", "Billing", "InProgress", fields: stripeFields ?? (Field("secret-key", "Secret or restricted key", "Secret", "Billing__Stripe__SecretKey", true, null, false, "api") + "," + Field("price-base", "Base plan price id", "Text", "Billing__Stripe__Prices__Base", true, "price_1", false, "api")), mode: "test",
                  displays: """{"label":"Webhook endpoint URL","value":"https://flow.example.test/api/billing/stripe/webhook","help":null}""")}}
              {{extraSteps}}
            ],"verifiedCount":1,"totalCount":2,"nextStepId":"stripe","canStoreSecrets":true,"restartRequired":false,"publicBaseUrl":"https://flow.example.test","gates":[]}
            """;
    }

    private readonly Handler _handler = new();

    private IRenderedComponent<SetupPage> RenderPage(FlowLedger.Web.Auth.OidcOptions? oidc = null, bool household = true)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(_handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddSingleton(oidc ?? new FlowLedger.Web.Auth.OidcOptions());
        JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = this.AddAuthorization();
        auth.SetAuthorized("operator");
        if (household)
        {
            auth.SetClaims(new System.Security.Claims.Claim(FlowLedger.Web.Auth.HouseholdAccess.Claim, "true"));
        }

        Render<MudBlazor.MudPopoverProvider>();
        return Render<SetupPage>();
    }

    [Fact]
    public void A_user_who_is_not_the_household_owner_sees_no_setup_and_the_page_calls_nothing()
    {
        var cut = RenderPage(new FlowLedger.Web.Auth.OidcOptions { Authority = "https://idp.test/", ClientId = "fl" }, household: false);

        cut.Markup.Should().Contain("only available to the household owner");
        cut.Markup.Should().NotContain("Stripe billing");
        _handler.Calls.Should().BeEmpty();
    }

    [Fact]
    public void The_page_resumes_at_the_first_unverified_step_and_shows_progress()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("1 of 2 required steps verified"));
        cut.Find("button[aria-current='step']").TextContent.Should().Contain("Stripe billing");
        cut.Find("h2.mud-typography-h5").TextContent.Should().Contain("Stripe billing");
        cut.Markup.Should().Contain("Test mode");
        cut.Find("[role='progressbar'][aria-label='Setup progress']").GetAttribute("aria-valuenow").Should().Be("50");
    }

    [Fact]
    public void Steps_are_listed_with_their_status_as_text_not_only_as_an_icon()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Find("nav[aria-label='Setup steps']"));
        var nav = cut.Find("nav[aria-label='Setup steps']").TextContent;
        nav.Should().Contain("Public address").And.Contain("Verified").And.Contain("Google sign-in").And.Contain("Not started, optional").And.Contain("In progress");
    }

    [Fact]
    public void The_status_text_inside_a_step_button_does_not_use_the_muted_colour()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.Find("nav[aria-label='Setup steps']"));

        cut.FindAll("nav button .fl-setup-status").Should().NotBeEmpty().And.OnlyContain(e => !e.ClassList.Contains("fl-muted"));
    }

    [Fact]
    public void A_social_step_shows_the_exact_redirect_uri_a_copy_button_and_the_console_link()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.Find("nav[aria-label='Setup steps']"));

        cut.FindAll("nav button").Single(b => b.TextContent.Contains("Google sign-in", StringComparison.Ordinal)).Click();

        cut.Find("input[value='https://flow.example.test/signin-google']").Should().NotBeNull();
        cut.Find("button[aria-label='Copy Redirect URI to register']").Should().NotBeNull();
        var link = cut.Find("a[href='https://console.cloud.google.com/apis/credentials']");
        link.GetAttribute("target").Should().Be("_blank");
        link.GetAttribute("rel").Should().Contain("noopener");
    }

    [Fact]
    public void Stripe_shows_the_webhook_url_and_a_live_mode_confirmation_that_needs_the_phrase()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("https://flow.example.test/api/billing/stripe/webhook"));
        var allow = cut.FindAll("button").Single(b => b.TextContent.Contains("Allow live keys", StringComparison.Ordinal));

        allow.HasAttribute("disabled").Should().BeTrue("live keys need the typed phrase first");
    }

    [Fact]
    public void A_secret_field_is_a_password_input_that_never_holds_a_value_and_a_set_secret_says_so()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Secret or restricted key"));

        var input = cut.Find("input[type='password']");

        input.GetAttribute("value").Should().BeNullOrEmpty();
        input.GetAttribute("placeholder").Should().Contain("Set. Leave blank to keep it.");
        cut.Markup.Should().NotContain(FakeSecret);
    }

    [Fact]
    public void Saving_sends_only_the_fields_that_were_edited_and_clears_the_secret_afterwards()
    {
        _handler.StepReply = SetupJson.Step("stripe", "Stripe billing", "Billing", "InProgress", mode: "test",
            fields: SetupJson.Field("secret-key", "Secret or restricted key", "Secret", "Billing__Stripe__SecretKey", true, null, false, "api"));
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.Find("input[type='password']"));

        cut.Find("input[type='password']").Change(FakeSecret);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();

        cut.WaitForAssertion(() => _handler.Calls.Should().Contain(c => c.Method == HttpMethod.Put && c.Path == "/api/setup/steps/stripe"));
        var put = _handler.Calls.Single(c => c.Method == HttpMethod.Put);
        put.Body.Should().Contain(FakeSecret).And.NotContain("price-base", "untouched fields are not sent");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Saved. Run Verify to check it."));
        cut.Find("input[type='password']").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Markup.Should().NotContain(FakeSecret);
    }

    [Fact]
    public void A_failed_verification_shows_the_actionable_text()
    {
        _handler.StepReply = """
            {"step":{"id":"stripe","title":"Stripe billing","group":"Billing","summary":"s","help":[],"kind":"Standard","optional":false,"requires":[],"blocked":false,"status":"Failed",
             "lastVerifiedUtc":null,"message":"Stripe rejected the key.","updatedUtc":null,"restartRequired":false,"fields":[],"links":[],"displays":[],"mode":"test","liveConfirmed":false,"keys":[]},
             "ok":false,"message":"Stripe rejected the key (invalid, expired or revoked). Copy a fresh secret key from the Stripe dashboard."}
            """;
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Verify").Should().BeTrue());

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Verify").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Copy a fresh secret key from the Stripe dashboard."));
        cut.Find(".mud-alert-text-error").TextContent.Should().Contain("Stripe rejected the key");
    }

    [Fact]
    public void A_locked_field_is_disabled_and_says_the_environment_wins()
    {
        _handler.Overview = SetupJson.Overview(stripeFields: SetupJson.Field("price-base", "Base plan price id", "Text", "Billing__Stripe__Prices__Base", true, "price_env", true, "api"));
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Locked by environment (Billing__Stripe__Prices__Base)"));
        cut.Find("input[value='price_env']").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void A_generated_key_is_shown_once_with_copy_and_download_and_needs_the_backup_checkbox()
    {
        var keys = """{"id":"directory-key","label":"Directory key","configKey":"TenantProtection:DirectoryKey","environmentName":"TenantProtection__DirectoryKey","description":"d","presentOnHost":false,"generatedKeyId":null,"backupConfirmed":false,"optional":true}""";
        _handler.Overview = SetupJson.Overview(extraSteps: "," + SetupJson.Step("keys", "Encryption and directory keys", "Foundation", "NotStarted", "Keys", keys: keys))
            .Replace("\"nextStepId\":\"stripe\"", "\"nextStepId\":\"keys\"", StringComparison.Ordinal);
        _handler.GenerateReply = """{"purpose":"directory-key","environmentName":"TenantProtection__DirectoryKey","value":"QUJDREVGRkdISUpLTE1OT1BRUlNUVVZXWFlaMDEyMzQ1Ng==","keyId":"a1b2c3d4"}""";
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Generate").Should().BeTrue());

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generate").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Shown once"));
        cut.Find("input[value='QUJDREVGRkdISUpLTE1OT1BRUlNUVVZXWFlaMDEyMzQ1Ng==']").Should().NotBeNull();
        cut.Find("a[download='flowledger-directory-key.txt']").GetAttribute("href").Should().StartWith("data:text/plain");
        cut.FindAll("button").Single(b => b.TextContent.Contains("Confirm backup", StringComparison.Ordinal)).HasAttribute("disabled").Should().BeTrue();
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
