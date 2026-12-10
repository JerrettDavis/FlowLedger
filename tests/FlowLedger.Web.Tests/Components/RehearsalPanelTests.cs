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
/// The pre-flight rehearsals hub (#338) inside the setup wizard: four stages in order with their stored results, the escrow paste dropped from the page as soon
/// as it is sent, the duplicate-tenant removal behind its typed confirmation, and named controls with theme colours only (light and dark).
/// </summary>
public sealed class RehearsalPanelTests : BunitContext, IAsyncLifetime
{
    private const string PastedKek = "PASTED-KEK-FAKE-not-a-real-key-0001";
    private const string Mirror = "22222222-2222-2222-2222-222222222222";

    private sealed class Handler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path, body));
            var reply = path switch
            {
                "/api/setup/rehearsals" => Overview("passed"),
                "/api/setup/rehearsals/escrow/prove" => $$"""{"proven":true,"message":"Escrow proven.","lines":["KEK: proven (id aabbccdd)."],"overview":{{Overview("passed")}}}""",
                "/api/setup/rehearsals/duplicates/detect" => $$"""
                    {"tenants":[
                      {"id":"11111111-1111-1111-1111-111111111111","status":"active","createdUtc":"2026-01-01T00:00:00Z","logins":1,"emails":["owner@example.test"],"lastLoginUtc":null,"accounts":3,"transactions":800,"isHousehold":true,"inMirroredPair":true,"recommended":false,"removable":false,"confirmationToken":null},
                      {"id":"{{Mirror}}","status":"active","createdUtc":"2026-02-01T00:00:00Z","logins":1,"emails":["twin@example.test"],"lastLoginUtc":null,"accounts":3,"transactions":735,"isHousehold":false,"inMirroredPair":true,"recommended":true,"removable":true,"confirmationToken":"remove-222222222222"}],
                     "pairs":[{"tenantA":"11111111-1111-1111-1111-111111111111","tenantB":"{{Mirror}}","rowsA":800,"rowsB":735,"matched":735,"coverage":1.0,"matchesAdr":true}],
                     "reasoning":"mirrors","expectedMirrorRows":735,"scope":"Primary shard only.","backup":{"finishedUtc":null,"verified":false,"fresh":false,"ageMinutes":null},"overview":{{Overview("failed")}}}
                    """,
                "/api/setup/rehearsals/duplicates/remove" => $$"""{"ok":true,"message":"Removed and verified.","rows":735,"files":0,"transactionsRemaining":0,"overview":{{Overview("passed")}}}""",
                var p when p.EndsWith("/verify", StringComparison.Ordinal) => """{"step":{"id":"rehearsal","title":"Pre-flight rehearsals","group":"Go live","summary":"s","help":[],"kind":"Rehearsal","optional":true,"requires":[],"blocked":false,"status":"InProgress","fields":[],"links":[],"displays":[],"liveConfirmed":false,"keys":[]},"ok":false,"message":"1 of 4"}""",
                _ => "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }

    private static string Overview(string escrowState) =>
        $$"""
        {"stages":[
          {"id":"escrow","order":1,"title":"Key escrow (KEK) rehearsal","state":"{{escrowState}}","dateUtc":null,"detail":"escrow detail","prerequisite":null,"notes":["DataAdmin:Key is not a generated key, so it cannot be proved here. Escrow it too."]},
          {"id":"duplicates","order":2,"title":"Duplicate tenant (ADR 0014)","state":"not-run","dateUtc":null,"detail":"dup detail","prerequisite":"Pass the key escrow rehearsal first.","notes":["Primary shard only."]},
          {"id":"stripe","order":3,"title":"Stripe (test mode)","state":"not-run","dateUtc":null,"detail":"stripe detail","prerequisite":null,"notes":["Switching to live and Stripe Tax stay manual."]},
          {"id":"smtp","order":4,"title":"Email (SMTP)","state":"failed","dateUtc":"2026-12-04T12:00:00Z","detail":"smtp detail","prerequisite":null,"notes":[]}
        ],"passedCount":0,"totalCount":4}
        """;

    private readonly Handler _handler = new();
    private IRenderedComponent<MudDialogProvider>? _dialogs;

    private IRenderedComponent<RehearsalPanel> RenderPanel(bool dark = false)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(new HttpClient(_handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Render<MudThemeProvider>(p => p.Add(x => x.Theme, FlowLedgerTheme.Instance).Add(x => x.IsDarkMode, dark));
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
        return Render<RehearsalPanel>();
    }

    [Fact]
    public void The_four_stages_show_in_order_with_state_as_text_and_the_help_in_the_step()
    {
        var cut = RenderPanel();

        cut.WaitForAssertion(() => cut.FindAll("section").Should().HaveCount(4));
        cut.FindAll("section h3").Select(h => h.TextContent.Trim()).Should().Equal(
            "1. Key escrow (KEK) rehearsal", "2. Duplicate tenant (ADR 0014)", "3. Stripe (test mode)", "4. Email (SMTP)");
        var text = cut.Markup;
        text.Should().Contain("Passed").And.Contain("Not run").And.Contain("Failed");
        text.Should().Contain("DataAdmin:Key").And.Contain("Primary shard only").And.Contain("Stripe Tax");
        text.Should().Contain("This is test mode").And.Contain("stay manual");
    }

    [Fact]
    public void Proving_the_escrow_sends_the_paste_once_and_empties_the_field_without_echoing_it()
    {
        var cut = RenderPanel();
        cut.WaitForAssertion(() => cut.FindAll("section").Should().HaveCount(4));

        cut.Find("input[type='password']").Input(PastedKek);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Prove the escrow copy", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Escrow proven."));
        _handler.Calls.Should().ContainSingle(c => c.Path.EndsWith("/escrow/prove", StringComparison.Ordinal)).Which.Body.Should().Contain(PastedKek);
        cut.Markup.Should().NotContain(PastedKek);
        cut.Find("input[type='password']").GetAttribute("value").Should().BeNullOrEmpty();
        _handler.Calls.Should().Contain(c => c.Path.EndsWith("/steps/rehearsal/verify", StringComparison.Ordinal), "the wizard step's own status is refreshed");
    }

    [Fact]
    public void Removing_a_tenant_needs_its_exact_typed_token_and_names_the_tenant_in_every_control()
    {
        var cut = RenderPanel();
        cut.WaitForAssertion(() => cut.FindAll("section").Should().HaveCount(4));
        cut.FindAll("button").Single(b => b.TextContent.Contains("Check for a duplicate tenant", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("remove-222222222222"));

        var remove = () => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove tenant 22222222");
        remove().HasAttribute("disabled").Should().BeTrue("nothing is typed yet");
        cut.Markup.Should().Contain("735").And.Contain("matches the 735 rows ADR 0014 recorded");
        cut.FindAll("label").Should().Contain(l => l.TextContent.Contains("Confirmation for tenant 22222222", StringComparison.Ordinal));

        var confirm = () => cut.FindAll("input").Single(i => i.Id is { } id && cut.FindAll($"label[for='{id}']").Any(l => l.TextContent.Contains("Confirmation for tenant", StringComparison.Ordinal)));
        confirm().Input("remove-222222222222 ");
        remove().HasAttribute("disabled").Should().BeTrue("a trailing space is not the token");
        confirm().Input("remove-222222222222");
        remove().HasAttribute("disabled").Should().BeFalse();
        remove().Click();
        _handler.Calls.Should().NotContain(c => c.Path.EndsWith("/duplicates/remove", StringComparison.Ordinal), "the dialog asks first");
        var dialogs = _dialogs!;
        dialogs.WaitForAssertion(() => dialogs.Markup.Should().Contain("Erase every row and file of tenant 22222222"));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Removed and verified."));
        _handler.Calls.Should().ContainSingle(c => c.Path.EndsWith("/duplicates/remove", StringComparison.Ordinal)).Which.Body.Should().Contain("remove-222222222222").And.Contain(Mirror);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Controls_are_named_links_are_absent_and_colours_come_from_the_theme(bool dark)
    {
        var cut = RenderPanel(dark);
        cut.WaitForAssertion(() => cut.FindAll("section").Should().HaveCount(4));

        foreach (var input in cut.FindAll("input:not([type='hidden']), select, textarea"))
        {
            var id = input.GetAttribute("id");
            var named = !string.IsNullOrWhiteSpace(input.GetAttribute("aria-label")) || (id is not null && cut.FindAll($"label[for='{id}']").Count > 0);
            named.Should().BeTrue($"an input must have an accessible name: {input.OuterHtml}");
        }

        foreach (var button in cut.FindAll("button"))
        {
            (!string.IsNullOrWhiteSpace(button.TextContent) || !string.IsNullOrWhiteSpace(button.GetAttribute("aria-label"))).Should().BeTrue($"a button must have a name: {button.OuterHtml}");
        }

        cut.FindAll("section").Select(s => s.GetAttribute("aria-labelledby")).Should().OnlyContain(id => id != null && cut.FindAll($"#{id}").Count == 1, "each stage is a region named by its heading");
        cut.Markup.Should().NotMatchRegex(@"style=""[^""]*(?<![-\w])(color|background-color)\s*:\s*(#|rgb)");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
