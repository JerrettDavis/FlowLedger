using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Shared;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

public sealed class QuickBooksPanelTests : BunitContext, IAsyncLifetime
{
    private const string Account = "11111111-1111-1111-1111-111111111111";

    private sealed class Handler : HttpMessageHandler
    {
        public bool Wizard { get; init; }
        public JsonElement Applied { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var action = request.RequestUri!.Segments[^1];
            if (action is "apply" or "setup")
            {
                Applied = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            }
            var json = action switch
            {
                "setup" => "{}",
                "status" when Wizard => """{"enabled":false,"canConfigure":true,"sandbox":true}""",
                "status" => """{"enabled":true,"company":"42","sandbox":true}""",
                "accounts" => """{"local":[{"id":"11111111-1111-1111-1111-111111111111","name":"Local","type":"Checking","currency":"USD"}],"remote":[{"id":"1","name":"Bank","type":"Bank","currency":"USD"},{"id":"2","name":"Tools","type":"Expense","currency":"USD"}],"categories":{}}""",
                "preview" => """[{"key":"ok","date":"2026-03-05","amount":-17,"description":"Tools","allowed":true},{"key":"dup","date":"2026-03-06","amount":-9,"description":"Cafe","allowed":true,"warning":"Possible duplicate"}]""",
                "apply" => """{"completed":1,"skipped":0}""",
                _ => throw new InvalidOperationException(action)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewAndApplyOnlyUnflaggedRows(bool export)
    {
        Services.AddMudServices();
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        Services.AddSingleton(new FlowLedgerApiClient(http, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        var panel = Render<QuickBooksPanel>();
        Task Click(string text) => panel.FindAll("button").Single(b => b.TextContent.Trim().StartsWith(text, StringComparison.Ordinal)).ClickAsync(new());
        await Click("Import or export");
        if (export)
        {
            panel.FindAll("select")[0].Change("export");
            panel.FindAll("select")[3].Change("2");
        }
        panel.FindAll("select")[1].Change(Account);
        panel.FindAll("select")[2].Change("1");
        await Click("Preview transactions");
        panel.Markup.Should().Contain("Possible duplicate");
        await Click("Select unflagged");
        await Click(export ? "Export to QuickBooks" : "Import into FlowLedger");
        panel.Markup.Should().Contain("Completed 1");
        var selection = handler.Applied.GetProperty("selection");
        selection.GetProperty("company").GetString().Should().Be("sandbox:42");
        selection.GetProperty("export").GetBoolean().Should().Be(export);
        handler.Applied.GetProperty("keys").EnumerateArray().Single().GetString().Should().Be("ok");
    }

    [Fact]
    public async Task WizardUsesTheCurrentWebOriginAndClearsTheSecret()
    {
        Services.AddMudServices();
        using var handler = new Handler { Wizard = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.example") };
        Services.AddSingleton(new FlowLedgerApiClient(http, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        var panel = Render<QuickBooksPanel>();
        Task Click(string text) => panel.FindAll("button").Single(b => b.TextContent.Trim() == text).ClickAsync(new());
        await Click("Set up QuickBooks");
        panel.Markup.Should().Contain("developer.intuit.com");
        await Click("Continue");
        var callback = panel.Find("input[readonly]").GetAttribute("value");
        callback.Should().Be("http://localhost/quickbooks/callback");
        panel.Find("input[type=checkbox]").Change(true);
        await Click("Continue");
        panel.Find("input[aria-label='Client ID']").Input("app-id");
        panel.Find("input[type=password]").Input("test-secret");
        await Click("Save keys");
        panel.Markup.Should().Contain("Authorize in Intuit").And.NotContain("test-secret");
        handler.Applied.GetProperty("redirectUri").GetString().Should().Be(callback);
        handler.Applied.GetProperty("sandbox").GetBoolean().Should().BeTrue();
        handler.Applied.GetProperty("clientSecret").GetString().Should().Be("test-secret");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
