using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>
/// "Connect bank" with several connectors configured: the user picks one, and a provider that cannot start (for example the Quiltt
/// Connector blocked in the browser) does not dead-end the user in a generic error.
/// </summary>
public sealed class SyncCoordinatorProviderChoiceTests : BunitContext, IAsyncLifetime
{
    private const string Quiltt = """{"id":"quiltt","name":"Quiltt","flow":"embedded"}""";
    private const string Bridge = """{"id":"simplefin","name":"SimpleFIN Bridge","flow":"bridge","url":"https://bridge.example/simplefin/"}""";

    private sealed class Handler(string linkOptions, bool paused, bool reject) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/api/integrations/simplefin/preview" when reject => Json(HttpStatusCode.BadRequest, "{}"),
                "/api/integrations/simplefin/preview" => Json(HttpStatusCode.OK, """{"previewId":"00000000-0000-0000-0000-000000000001","accounts":[{"id":"a","name":"Savings"}]}"""),
                "/api/integrations/simplefin/select" => Json(HttpStatusCode.NoContent, "{}"),
                "/api/sync" when paused => Json(HttpStatusCode.OK, """{"paused":true,"pausedReason":"Paused"}"""),
                "/api/sync" => Json(HttpStatusCode.OK, """{"transactionsAdded":3}"""),
                "/api/integrations/link-options" => Json(HttpStatusCode.OK, linkOptions),
                "/api/integrations/quiltt/session" => Json(HttpStatusCode.OK, """{"scriptUrl":"https://cdn.example/c.js","connectorId":"c","token":"t"}"""),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private SyncCoordinator Arrange(string linkOptions, bool paused = false, bool reject = false)
    {
        Services.AddSingleton<IConfiguration>(new ConfigurationManager());
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(new Handler(linkOptions, paused, reject)) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddScoped<SyncCoordinator>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Services.GetRequiredService<SyncCoordinator>();
    }

    [Fact]
    public async Task A_single_connector_starts_without_asking()
    {
        var sync = Arrange($"[{Bridge}]");

        await sync.ConnectBankAsync();

        JSInterop.Invocations.Should().Contain(i => i.Identifier == "open" && (string?)i.Arguments[0] == "https://bridge.example/simplefin/");
        Services.GetRequiredService<ISnackbar>().ShownSnackbars.Should().ContainSingle().Which.Message!.Should().Contain("Bridge");
    }

    [Fact]
    public async Task Several_connectors_let_the_user_pick_and_the_pick_is_the_one_started()
    {
        var sync = Arrange($"[{Quiltt},{Bridge}]");
        var provider = Render<MudDialogProvider>();

        var connecting = sync.ConnectBankAsync();
        await provider.WaitForAssertionAsync(() => provider.FindAll("button").Should().Contain(b => b.TextContent.Contains("SimpleFIN Bridge")));
        provider.FindAll("button").First(b => b.TextContent.Contains("SimpleFIN Bridge")).Click();
        await connecting;

        JSInterop.Invocations.Should().Contain(i => i.Identifier == "open");
        JSInterop.Invocations.Should().NotContain(i => i.Identifier == "flowledgerQuiltt.open");
    }

    [Fact]
    public async Task A_connector_that_fails_to_start_offers_the_others_instead_of_a_dead_end()
    {
        var sync = Arrange($"[{Quiltt},{Bridge}]");
        JSInterop.Setup<QuilttConnectResult>("flowledgerQuiltt.open", _ => true).SetException(new JSException("Could not load the Quiltt connector."));
        var provider = Render<MudDialogProvider>();

        var connecting = sync.ConnectBankAsync();
        await provider.WaitForAssertionAsync(() => provider.FindAll("button").Should().Contain(b => b.TextContent.Contains("Quiltt")));
        provider.FindAll("button").First(b => b.TextContent.Contains("Quiltt")).Click();
        await connecting; // with only SimpleFIN left, it starts directly instead of showing a one-item chooser

        var snackbar = Services.GetRequiredService<ISnackbar>();
        snackbar.ShownSnackbars.Should().Contain(s => s.Message != null && s.Message.Contains("Quiltt could not be started"));
        JSInterop.Invocations.Should().Contain(i => i.Identifier == "open" && (string?)i.Arguments[0] == "https://bridge.example/simplefin/");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_bridge_masks_credentials_and_starts_sync_after_saving(bool saas)
    {
        var sync = Arrange("""[{"id":"SimpleFIN","name":"SimpleFIN Bridge","flow":"personal-bridge"}]""");
        Services.GetRequiredService<IConfiguration>()["SAAS_MODE"] = saas.ToString();
        var provider = Render<MudDialogProvider>();
        var connecting = sync.ConnectBankAsync();
        await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain("Link your bank"));
        provider.Markup.Should().Contain(saas ? "separate from any app subscription" : "SimpleFIN sets and collects its own fees");
        provider.Markup.Contains("subscription", StringComparison.OrdinalIgnoreCase).Should().Be(saas);
        provider.Find("img").GetAttribute("src").Should().EndWith("bank.svg");
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Next").HasAttribute("disabled").Should().BeTrue();
        provider.Find("input[type=checkbox]").Change(true);
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Next").Click();
        provider.Markup.Should().Contain("Create a setup token");
        provider.Find("input[type=checkbox]").Change(true);
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Next").Click();
        await provider.WaitForAssertionAsync(() => provider.FindAll("input[type=password]").Should().ContainSingle());
        provider.Find("input[type=password]").Input("fake-credential");
        provider.FindAll("button").Single(b => b.TextContent.Contains("Choose accounts")).Click();
        await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain("Choose what to share"));
        provider.FindAll("button").Single(b => b.TextContent.Contains("Connect and sync")).HasAttribute("disabled").Should().BeTrue();
        provider.Find("input[type=checkbox]").Change(true);
        provider.FindAll("button").First(b => b.TextContent.Contains("Connect and sync")).Click();
        await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain("Verify your first sync"));
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Finish").HasAttribute("disabled").Should().BeTrue();
        provider.Find("input[type=checkbox]").Change(true);
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Finish").Click();
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
        sync.Announcement.Should().Contain("3 new transactions");
        provider.Markup.Should().NotContain("fake-credential");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shortcut_distinguishes_rejected_tokens_from_saved_but_paused_sync(bool reject)
    {
        var sync = Arrange("""[{"id":"SimpleFIN","name":"SimpleFIN Bridge","flow":"personal-bridge"}]""", paused: true, reject: reject);
        var provider = Render<MudDialogProvider>();
        var connecting = sync.ConnectBankAsync();
        await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain("Link your bank"));
        provider.FindAll("button").Single(b => b.TextContent.Contains("I already have")).Click();
        provider.Find("input[type=password]").Input("one-use-only");
        provider.FindAll("button").Single(b => b.TextContent.Contains("Choose accounts")).Click();
        if (!reject)
        {
            await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain("Choose what to share"));
            provider.Find("input[type=checkbox]").Change(true);
            provider.FindAll("button").Single(b => b.TextContent.Contains("Connect and sync")).Click();
        }
        await provider.WaitForAssertionAsync(() => provider.Markup.Should().Contain(reject ? "fresh token" : "Retry sync"));
        provider.Markup.Should().NotContain("one-use-only");
        provider.FindAll("input[type=password]").Should().HaveCount(reject ? 1 : 0);
        provider.FindAll("button").Single(b => b.TextContent.Trim() == (reject ? "Cancel" : "Close")).Click();
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
