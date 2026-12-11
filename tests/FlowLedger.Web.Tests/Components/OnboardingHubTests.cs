using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Setup;
using FlowLedger.Web.Theme;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>
/// The onboarding hub (#338): the list is rendered in the order the API gives, every status is printed as a word (never colour alone), a blocked item names what
/// blocks it, the next action is a real link, and nothing is styled with a hard-coded colour that would escape the light and dark themes.
/// </summary>
public sealed class OnboardingHubTests : BunitContext, IAsyncLifetime
{
    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    private sealed class Handler(string hub, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(hub, Encoding.UTF8, "application/json") });
    }

    private static string Item(int order, string id, string title, string status, string detail, string blockers, string label, string route, bool next = false, bool optional = false, string kind = "step") =>
        $$$"""{"id":"{{{id}}}","kind":"{{{kind}}}","order":{{{order}}},"title":"{{{title}}}","group":"G","status":"{{{status}}}","optional":{{{optional.ToString().ToLowerInvariant()}}},"detail":"{{{detail}}}","blockedBy":[{{{blockers}}}],"action":{"label":"{{{label}}}","route":"{{{route}}}"},"isNext":{{{next.ToString().ToLowerInvariant()}}}}""";

    private const string NextJson = """{"itemId":"smtp","title":"Email (SMTP)","why":"Required: 1 of 3 required steps are verified.","action":{"label":"Fix Email (SMTP)","route":"/setup?step=smtp"}}""";

    private static string BuildHub(string nextJson, string headline) => $$"""
        {"items":[
          {{Item(1, "public-base-url", "Public address", "verified", "Done.", "", "Review Public address", "/setup?step=public-base-url")}},
          {{Item(2, "smtp", "Email (SMTP)", "failed", "The last check failed: 535 authentication failed", "", "Fix Email (SMTP)", "/setup?step=smtp", next: true)}},
          {{Item(3, "turnstile", "Bot protection", "blocked", "Finish Email (SMTP) first; this step builds on it.", "{\"id\":\"smtp\",\"title\":\"Email (SMTP)\"}", "Do Email (SMTP) first", "/setup?step=smtp", optional: true)}},
          {{Item(4, "rehearsal:escrow", "Rehearsal: Key escrow (KEK) rehearsal", "optional", "Not run yet.", "", "Run Key escrow (KEK) rehearsal", "/setup?step=rehearsal", optional: true, kind: "rehearsal")}}
        ],"verifiedCount":1,"totalCount":3,"rehearsalsPassed":0,"rehearsalsTotal":4,"headline":"{{headline}}","next":{{nextJson}},"gates":[]}
        """;

    private static readonly string Hub = BuildHub(NextJson, "Next: Fix Email (SMTP).");

    private IRenderedComponent<OnboardingHub> RenderHub(string body, bool dark = false, HttpStatusCode status = HttpStatusCode.OK)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(new HttpClient(new Handler(body, status)) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Render<MudThemeProvider>(p => p.Add(x => x.Theme, FlowLedgerTheme.Instance).Add(x => x.IsDarkMode, dark));
        Render<MudPopoverProvider>();
        return Render<OnboardingHub>();
    }

    [Fact]
    public void Items_render_in_order_with_the_status_as_text_and_the_blocker_named()
    {
        var cut = RenderHub(Hub);

        cut.WaitForAssertion(() => cut.FindAll("ol li section").Should().HaveCount(4));
        cut.FindAll("ol li section h3").Select(h => h.TextContent.Trim()).Should().Equal(
            "1. Public address", "2. Email (SMTP)", "3. Bot protection", "4. Rehearsal: Key escrow (KEK) rehearsal");
        var markup = cut.Markup;
        markup.Should().Contain("Verified").And.Contain("Needs attention").And.Contain("Blocked").And.Contain("Optional, not started");
        markup.Should().Contain("Blocked by: Email (SMTP).").And.Contain("535 authentication failed");
        markup.Should().Contain("Recommended", "a rehearsal is labelled as recommended");
        cut.Find("#hub-progress").TextContent.Should().Contain("1 of 3 required steps verified").And.Contain("0 of 4 rehearsals passed");
    }

    [Fact]
    public void The_next_action_is_a_real_link_to_the_step_and_only_that_item_is_marked_current()
    {
        var cut = RenderHub(Hub);

        cut.WaitForAssertion(() => cut.Find("#hub-next-action"));
        var next = cut.Find("a#hub-next-action");
        next.GetAttribute("href").Should().Be("setup?step=smtp");
        next.TextContent.Trim().Should().Be("Fix Email (SMTP)");
        cut.Find("#hub-next-why").TextContent.Should().Contain("Required");
        cut.FindAll("section[aria-current='step']").Should().ContainSingle().Which.QuerySelector("h3")!.TextContent.Should().Contain("Email (SMTP)");
        cut.FindAll("ol li a").Select(a => a.GetAttribute("href")).Should().Contain("setup?step=public-base-url").And.Contain("setup?step=rehearsal");
    }

    [Fact]
    public void When_nothing_is_left_the_hub_says_so_and_points_at_the_wizard()
    {
        var done = BuildHub("null", "Everything is set up: 3 of 3 required steps verified, 4 of 4 rehearsals passed.");

        var cut = RenderHub(done);

        cut.WaitForAssertion(() => cut.Find("#hub-next-title").TextContent.Should().Contain("Everything is set up"));
        cut.FindAll("#hub-next-action").Should().BeEmpty();
        cut.Find("a#hub-open-wizard").GetAttribute("href").Should().Be("setup");
    }

    [Fact]
    public void An_unavailable_wizard_shows_a_plain_explanation()
    {
        var cut = RenderHub("{}", status: HttpStatusCode.NotFound);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("not available"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_hard_coded_colour_escapes_the_theme_and_every_control_has_a_name(bool dark)
    {
        var cut = RenderHub(Hub, dark);
        cut.WaitForAssertion(() => cut.FindAll("ol li section").Should().HaveCount(4));

        cut.Markup.Should().NotContainAny("style=\"color", "style=\"background", "#fff", "#000");
        foreach (var link in cut.FindAll("a"))
        {
            link.TextContent.Trim().Should().NotBeEmpty("a link needs an accessible name");
        }

        cut.FindAll("ol[aria-label]").Should().ContainSingle();
        cut.FindAll("section").Should().OnlyContain(s => s.HasAttribute("aria-labelledby"));
    }
}
