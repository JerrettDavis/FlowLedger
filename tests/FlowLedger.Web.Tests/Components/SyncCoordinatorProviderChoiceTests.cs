using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Services;
using FluentAssertions;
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

    private sealed class Handler(string linkOptions) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/api/integrations/simplefin" => Json(HttpStatusCode.NoContent, "{}"),
                "/api/sync" => Json(HttpStatusCode.OK, """{"transactionsAdded":3}"""),
                "/api/integrations/link-options" => Json(HttpStatusCode.OK, linkOptions),
                "/api/integrations/quiltt/session" => Json(HttpStatusCode.OK, """{"scriptUrl":"https://cdn.example/c.js","connectorId":"c","token":"t"}"""),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private SyncCoordinator Arrange(string linkOptions)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(new Handler(linkOptions)) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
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

    [Fact]
    public async Task Personal_bridge_masks_credentials_and_starts_sync_after_saving()
    {
        var sync = Arrange("""[{"id":"SimpleFIN","name":"SimpleFIN Bridge","flow":"personal-bridge"}]""");
        var provider = Render<MudDialogProvider>();
        var connecting = sync.ConnectBankAsync();
        await provider.WaitForAssertionAsync(() => provider.FindAll("input[type=password]").Should().ContainSingle());
        provider.Find("input[type=password]").Input("fake-credential");
        provider.FindAll("button").First(b => b.TextContent.Contains("Connect and sync")).Click();
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
        sync.Announcement.Should().Contain("3 new transactions");
        provider.Markup.Should().NotContain("fake-credential");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
