using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

public sealed class PluginApiFactory : FlowLedgerApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<IIntegrationPlugin, FakePlugin>());
    }

    internal sealed class FakePlugin : IPluginConnection
    {
        private bool _connected;

        public PluginDescriptor Descriptor { get; } = new(
            "fake", "Fake Books", PluginAuthKind.ApiToken, PluginCapabilities.ImportTransactions,
            "Fake-", "fake-books", ["books.example"], false);

        public Task<PluginStatus> StatusAsync(CancellationToken ct) =>
            Task.FromResult(new PluginStatus("fake", true, _connected, _connected ? "Acme" : null, null, _connected ? "Connected" : "NotConnected", null));

        public Task ConfigureAsync(PluginSetup setup, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(setup.Token))
            {
                throw new PluginValidationException("token", "Token is required.");
            }

            _connected = true;
            return Task.CompletedTask;
        }

        public Task<PluginTestResult> TestAsync(CancellationToken ct) => Task.FromResult(new PluginTestResult(_connected, "Acme", null));

        public Task DisconnectAsync(CancellationToken ct)
        {
            _connected = false;
            return Task.CompletedTask;
        }
    }
}

[Collection("ApiIntegration")]
public sealed class PluginEndpointTests(PluginApiFactory factory)
{
    private const string Base = "/api/integrations/plugins";

    [Fact]
    public async Task List_returns_descriptors_for_enabled_plugins()
    {
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());

        var list = await client.GetFromJsonAsync<JsonElement>(Base + "/");

        var fake = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "fake");
        fake.GetProperty("displayName").GetString().Should().Be("Fake Books");
        fake.GetProperty("enabled").GetBoolean().Should().BeTrue();
        var quickBooks = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "quickbooks");
        quickBooks.GetProperty("enabled").GetBoolean().Should().BeFalse("a descriptor-only plugin has no connection to enable");
    }

    [Fact]
    public async Task Unknown_plugin_is_404()
    {
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());

        (await client.GetAsync(Base + "/nope/status")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync(Base + "/nope/test", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync(Base + "/nope/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(Base + "/nope/setup", new PluginSetup("https://x", "t"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(Base + "/quickbooks/status")).StatusCode.Should().Be(HttpStatusCode.NotFound, "QuickBooks has no generic connection");
    }

    [Fact]
    public async Task Setup_requires_authenticated_tenant_member()
    {
        using var anonymous = factory.CreateClient();
        (await anonymous.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", "t"))).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);

        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());
        (await client.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", "t"))).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<JsonElement>(Base + "/fake/status")).GetProperty("connected").GetBoolean().Should().BeTrue();
        (await client.PostAsync(Base + "/fake/test", null)).EnsureSuccessStatusCode();
        (await client.PostAsync(Base + "/fake/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Validation_failure_is_a_422_on_that_field()
    {
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());

        using var response = await client.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", ""));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").GetProperty("token")[0].GetString().Should().Be("Token is required.");
    }
}
