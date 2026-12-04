using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FlowLedger.Web.Theme;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>
/// /setup structure checks (#312) under the app theme in light and dark: every step has named controls, no hard-coded colour that would escape the theme,
/// external links are safe. The rendered-contrast axe sweep of the same page runs in the E2E <c>SetupAccessibilityTests</c>.
/// </summary>
public sealed class SetupPageAccessibilityTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler(string overview) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/setup" ? overview : "{}", Encoding.UTF8, "application/json"),
            });
    }

    private static string Field(string key, string label, string kind, bool isSet = false) =>
        $$"""{"key":"{{key}}","label":"{{label}}","kind":"{{kind}}","configKey":"X:{{key}}","environmentName":"X__{{key}}","required":true,"help":"Help for {{label}}","choices":{{(kind == "Choice" ? "[\"sandbox\",\"production\"]" : "null")}},"placeholder":null,"value":null,"isSet":{{isSet.ToString().ToLowerInvariant()}},"source":"none","locked":false,"applies":"environment"}""";

    private static string Step(string id, string title, string fields, string status = "NotStarted") =>
        $$"""{"id":"{{id}}","title":"{{title}}","group":"Data providers","summary":"{{title}} summary","help":["Help for {{id}}"],"kind":"Standard","optional":true,"requires":[],"blocked":false,"status":"{{status}}","lastVerifiedUtc":null,"message":null,"updatedUtc":null,"restartRequired":false,"fields":[{{fields}}],"links":[{"label":"{{title}} console","url":"https://example.test/{{id}}"}],"displays":[{"label":"Webhook URL","value":"https://flow.example.test/{{id}}","help":null}],"mode":null,"liveConfirmed":false,"keys":[]}""";

    private static readonly string Overview = $$"""
        {"steps":[
          {{Step("simplefin", "SimpleFIN Bridge", Field("access-url", "Access URL", "Secret", true), "Verified")}},
          {{Step("mx", "MX bank data", Field("environment", "Environment", "Choice") + "," + Field("client-id", "Client id", "Text") + "," + Field("api-key", "API key", "Secret"), "Failed")}},
          {{Step("quiltt", "Quiltt", Field("api-key", "API key secret", "Secret") + "," + Field("connector", "Connector id", "Text"))}}
        ],"verifiedCount":1,"totalCount":3,"nextStepId":"mx","canStoreSecrets":true,"restartRequired":false,"publicBaseUrl":"https://flow.example.test","gates":[]}
        """;

    private IRenderedComponent<SetupPage> RenderPage(bool dark)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(new HttpClient(new Handler(Overview)) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddSingleton(new FlowLedger.Web.Auth.OidcOptions());
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization().SetAuthorized("operator");
        Render<MudThemeProvider>(p => p.Add(x => x.Theme, FlowLedgerTheme.Instance).Add(x => x.IsDarkMode, dark));
        Render<MudPopoverProvider>();
        return Render<SetupPage>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_step_has_labelled_controls_safe_links_and_no_hard_coded_colours(bool dark)
    {
        var cut = RenderPage(dark);
        cut.WaitForAssertion(() => cut.Find("nav[aria-label='Setup steps']"));

        var stepButtons = cut.FindAll("nav[aria-label='Setup steps'] button").Select(b => b.TextContent).ToList();
        stepButtons.Should().HaveCount(3);
        for (var i = 0; i < stepButtons.Count; i++)
        {
            cut.FindAll("nav[aria-label='Setup steps'] button")[i].Click();
            AssertAccessible(cut, stepButtons[i]);
        }

        cut.Find("[role='progressbar'][aria-label='Setup progress']").Should().NotBeNull();
        cut.FindAll("h1").Should().ContainSingle("the page has exactly one top-level heading");
    }

    private static void AssertAccessible(IRenderedComponent<SetupPage> cut, string step)
    {
        foreach (var input in cut.FindAll("input:not([type='hidden']), select, textarea"))
        {
            var id = input.GetAttribute("id");
            var named = !string.IsNullOrWhiteSpace(input.GetAttribute("aria-label"))
                        || !string.IsNullOrWhiteSpace(input.GetAttribute("aria-labelledby"))
                        || (id is not null && cut.FindAll($"label[for='{id}']").Count > 0);
            named.Should().BeTrue($"an input on the '{step}' step must have an accessible name: {input.OuterHtml}");
        }

        foreach (var button in cut.FindAll("button"))
        {
            var named = !string.IsNullOrWhiteSpace(button.TextContent) || !string.IsNullOrWhiteSpace(button.GetAttribute("aria-label"));
            named.Should().BeTrue($"a button on the '{step}' step must have a name: {button.OuterHtml}");
        }

        foreach (var link in cut.FindAll("a[target='_blank']"))
        {
            link.GetAttribute("rel").Should().Contain("noopener", $"external links on the '{step}' step must not leak the opener");
        }

        cut.Markup.Should().NotMatchRegex(@"style=""[^""]*(?<![-\w])(color|background-color)\s*:\s*(#|rgb)", $"the '{step}' step must take its colours from the theme, not hard-coded values, to stay readable in light and dark");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
