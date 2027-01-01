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

public sealed class InvoiceNinjaPanelTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler(string status, string hosts = "[]", string submitted = "") : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public JsonElement Setup { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var call = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            Calls.Add(call);
            if (call.EndsWith("/setup", StringComparison.Ordinal))
            {
                Setup = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            }

            var json = call switch
            {
                "GET /api/integrations/plugins/invoice-ninja/status" => status,
                "GET /api/integrations/plugins/invoice-ninja/hosts" => hosts,
                "POST /api/integrations/plugins/invoice-ninja/hosts" => submitted,
                "POST /api/integrations/plugins/invoice-ninja/setup" => null,
                "POST /api/integrations/plugins/invoice-ninja/test" => """{"ok":true,"company":"Acme","error":null}""",
                "POST /api/integrations/plugins/invoice-ninja/disconnect" => null,
                _ => throw new InvalidOperationException(call)
            };
            return json is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private const string NotConnected = """{"pluginId":"invoice-ninja","enabled":true,"connected":false,"company":null,"host":null,"state":"NotConnected","message":null}""";
    private const string Connected = """{"pluginId":"invoice-ninja","enabled":true,"connected":true,"company":"Acme","host":"https://invoicing.co","state":"Connected","message":null}""";
    private const string Pending = """{"pluginId":"invoice-ninja","enabled":true,"connected":false,"company":null,"host":"https://ninja.example.com","state":"HostPending","message":"This server is waiting for an operator to approve it."}""";

    private const string NeedsAttention = """{"pluginId":"invoice-ninja","enabled":true,"connected":false,"company":"Acme","host":"https://ninja.example.com","state":"NeedsAttention","message":"Invoice Ninja rejected the saved API token."}""";

    private static string HostJson(string status, string? reason = null, string host = "https://ninja.example.com") =>
        $$"""{"pluginId":"invoice-ninja","host":"{{host}}","status":"{{status}}","reason":{{(reason is null ? "null" : $"\"{reason}\"")}},"decidedAt":null,"probe":null,"probedAt":null}""";

    private IRenderedComponent<InvoiceNinjaPanel> Render(Handler handler)
    {
        Services.AddMudServices();
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        Services.AddSingleton(new FlowLedgerApiClient(http, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Render<InvoiceNinjaPanel>();
    }

    private static Task Click(IRenderedComponent<InvoiceNinjaPanel> panel, string text) =>
        panel.FindAll("button").Single(b => b.TextContent.Trim() == text).ClickAsync(new());

    [Fact]
    public async Task Unlisted_host_offers_Submit_for_validation()
    {
        using var handler = new Handler(NotConnected, submitted: HostJson("Pending"));
        var panel = Render(handler);
        panel.Find("input[aria-label='Server address']").Input("https://ninja.example.com");
        panel.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Submit for validation").And.NotContain("Connect");

        await Click(panel, "Submit for validation");

        handler.Calls.Should().Contain("POST /api/integrations/plugins/invoice-ninja/hosts").And.NotContain("POST /api/integrations/plugins/invoice-ninja/setup");
        panel.Markup.Should().Contain("Pending");
    }

    [Fact]
    public async Task Official_host_connects_directly()
    {
        using var handler = new Handler(NotConnected);
        var panel = Render(handler);
        await Click(panel, "Use invoicing.co");
        panel.Find("input[aria-label='Server address']").GetAttribute("value").Should().Be("https://invoicing.co");
        panel.Find("input[type=password]").Input("tok-123");
        await Click(panel, "Connect");

        handler.Setup.GetProperty("baseUrl").GetString().Should().Be("https://invoicing.co");
        handler.Setup.GetProperty("token").GetString().Should().Be("tok-123");
        handler.Calls.Should().NotContain("POST /api/integrations/plugins/invoice-ninja/hosts");
    }

    private const string NotConnectedLocalAllowed =
        """{"pluginId":"invoice-ninja","enabled":true,"connected":false,"company":null,"host":null,"state":"NotConnected","message":null,"localNetworkAllowed":true}""";

    [Fact]
    public async Task Household_owner_connects_a_local_server_directly()
    {
        using var handler = new Handler(NotConnectedLocalAllowed);
        var panel = Render(handler);
        panel.Find("input[aria-label='Server address']").Input("http://192.168.1.20");

        panel.FindAll("input[type=password]").Should().ContainSingle("the household owner may connect a local server without an approval");
        panel.Find("input[type=password]").Input("tok-123");
        await Click(panel, "Connect");

        handler.Setup.GetProperty("baseUrl").GetString().Should().Be("http://192.168.1.20");
        handler.Calls.Should().NotContain("POST /api/integrations/plugins/invoice-ninja/hosts");
        // A public server of the owner's still needs an approval, so submitting for validation stays on offer.
        panel.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Submit for validation");
    }

    [Fact]
    public void Without_the_local_network_exception_a_local_server_goes_through_validation()
    {
        using var handler = new Handler(NotConnected);
        var panel = Render(handler);
        panel.Find("input[aria-label='Server address']").Input("http://192.168.1.20");

        panel.FindAll("input[type=password]").Should().BeEmpty();
        panel.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Submit for validation").And.NotContain("Connect");
    }

    [Fact]
    public void Pending_shows_status_and_hides_token_field()
    {
        using var handler = new Handler(Pending, hosts: $"[{HostJson("Pending")}]");
        var panel = Render(handler);

        panel.Markup.Should().Contain("waiting for an operator").And.Contain("Run Test connection");
        panel.FindAll("input[type=password]").Should().BeEmpty();
        panel.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Test connection");
    }

    [Fact]
    public void Approved_pending_host_prompts_for_a_test()
    {
        using var handler = new Handler(Pending, hosts: $"[{HostJson("Approved")}]");
        var panel = Render(handler);

        panel.Markup.Should().Contain("was approved").And.Contain("Run Test connection");
    }

    [Fact]
    public void Rejected_host_shows_the_reason()
    {
        using var handler = new Handler(Pending, hosts: $"[{HostJson("Rejected", "Not an Invoice Ninja server")}]");
        var panel = Render(handler);

        panel.Markup.Should().Contain("Not an Invoice Ninja server");
    }

    [Fact]
    public async Task Token_input_is_password_type_and_never_rendered_back()
    {
        using var handler = new Handler(NotConnected);
        var panel = Render(handler);
        await Click(panel, "Use invoicing.co");
        panel.Find("input[aria-label='API token']").GetAttribute("type").Should().Be("password");
        panel.Find("input[type=password]").Input("super-secret-token");
        await Click(panel, "Connect");

        panel.Markup.Should().NotContain("super-secret-token");
    }

    [Fact]
    public async Task Connected_shows_company_host_and_can_test_and_disconnect()
    {
        using var handler = new Handler(Connected);
        var panel = Render(handler);
        panel.Markup.Should().Contain("Acme").And.Contain("https://invoicing.co");

        await Click(panel, "Test connection");
        panel.Markup.Should().Contain("Connection works");
        await Click(panel, "Disconnect");

        handler.Calls.Should().Contain("POST /api/integrations/plugins/invoice-ninja/disconnect");
    }

    [Fact]
    public async Task Needs_attention_can_test_the_retained_token()
    {
        using var handler = new Handler(NeedsAttention);
        var panel = Render(handler);
        panel.Markup.Should().Contain("rejected the saved API token");
        panel.FindAll("input[aria-label='Server address']").Should().NotBeEmpty("the reconnect form stays available");

        await Click(panel, "Test connection");

        handler.Calls.Should().Contain("POST /api/integrations/plugins/invoice-ninja/test");
        panel.Markup.Should().Contain("Connection works");
    }

    [Fact]
    public async Task Needs_attention_can_disconnect_the_retained_token()
    {
        using var handler = new Handler(NeedsAttention);
        var panel = Render(handler);

        await Click(panel, "Disconnect");

        handler.Calls.Should().Contain("POST /api/integrations/plugins/invoice-ninja/disconnect");
    }

    [Theory]
    [InlineData("https://billing.example.com.", "https://billing.example.com")]           // trailing dot
    [InlineData("https://Billing.Example.com:443/app", "https://billing.example.com")]      // case, default port, path
    [InlineData("https://bücher.example.com", null)]                                       // IDN: the API answers with punycode
    [InlineData("https://XN--BCHER-KVA.example.com", null)]                                // uppercase punycode spelling
    public void Approved_host_is_recognised_in_any_spelling_the_api_treats_as_the_same(string typed, string? canonical)
    {
        canonical ??= "https://" + new System.Globalization.IdnMapping().GetAscii("bücher.example.com");
        using var handler = new Handler(NotConnected, hosts: $"[{HostJson("Approved", host: canonical)}]");
        var panel = Render(handler);

        panel.Find("input[aria-label='Server address']").Input(typed);

        panel.FindAll("input[aria-label='API token']").Should().ContainSingle($"{typed} is the approved {canonical}");
        panel.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Connect").And.NotContain("Submit for validation");
    }

    [Fact]
    public async Task Submitted_host_matches_the_canonical_host_the_api_returned()
    {
        using var handler = new Handler(NotConnected, submitted: HostJson("Approved", host: "https://billing.example.com"));
        var panel = Render(handler);
        panel.Find("input[aria-label='Server address']").Input("https://billing.example.com.");

        await Click(panel, "Submit for validation");

        panel.FindAll("input[aria-label='API token']").Should().ContainSingle();
    }

    [Fact]
    public void Disabled_hides_card()
    {
        using var handler = new Handler("""{"pluginId":"invoice-ninja","enabled":false,"connected":false,"company":null,"host":null,"state":"Disabled","message":"off"}""");
        var panel = Render(handler);

        panel.Markup.Trim().Should().BeEmpty();
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
