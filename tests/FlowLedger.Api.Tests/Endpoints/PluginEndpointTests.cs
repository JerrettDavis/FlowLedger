using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Plugins;
using System.Collections.Concurrent;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

public sealed class PluginApiFactory : FlowLedgerApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IIntegrationPlugin, FakePlugin>();
            services.AddKeyedScoped<IPluginConnection, FakeConnection>("fake");
        });
    }

    /// <summary>Singleton descriptor only: the connection below is scoped and tenant-bound.</summary>
    internal sealed class FakePlugin : IIntegrationPlugin
    {
        public PluginDescriptor Descriptor { get; } = new(
            "fake", "Fake Books", PluginAuthKind.ApiToken, PluginCapabilities.ImportTransactions,
            "Fake-", "fake-books", ["books.example"], false);
    }

    internal sealed class FakeConnection(ITenantContext tenant) : IPluginConnection
    {
        private static readonly ConcurrentDictionary<Guid, bool> Connected = new();

        public Task<PluginStatus> StatusAsync(CancellationToken ct)
        {
            var on = Connected.GetValueOrDefault(tenant.TenantId);
            return Task.FromResult(new PluginStatus("fake", true, on, on ? "Acme" : null, null, on ? "Connected" : "NotConnected", null));
        }

        public Task ConfigureAsync(PluginSetup setup, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(setup.Token))
            {
                throw new PluginValidationException("token", "Token is required.");
            }

            Connected[tenant.TenantId] = true;
            return Task.CompletedTask;
        }

        public Task<PluginTestResult> TestAsync(CancellationToken ct) =>
            Task.FromResult(new PluginTestResult(Connected.GetValueOrDefault(tenant.TenantId), "Acme", null));

        public Task DisconnectAsync(CancellationToken ct)
        {
            Connected[tenant.TenantId] = false;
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

    [Fact]
    public async Task Plugin_state_is_isolated_between_tenants()
    {
        using var a = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var b = factory.CreateAuthenticatedClient(Guid.NewGuid());

        (await a.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", "t"))).EnsureSuccessStatusCode();

        (await a.GetFromJsonAsync<JsonElement>(Base + "/fake/status")).GetProperty("state").GetString().Should().Be("Connected");
        (await b.GetFromJsonAsync<JsonElement>(Base + "/fake/status")).GetProperty("state").GetString().Should().Be("NotConnected");
    }

    [Fact]
    public async Task Responses_never_contain_the_posted_token()
    {
        const string token = "super-secret-token-123";
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());

        var bodies = new List<string>();
        var setup = await client.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", token));
        bodies.Add(await setup.Content.ReadAsStringAsync());
        bodies.Add(await client.GetStringAsync(Base + "/fake/status"));
        bodies.Add(await (await client.PostAsync(Base + "/fake/test", null)).Content.ReadAsStringAsync());
        bodies.Add(await client.GetStringAsync(Base + "/"));
        var invalid = await client.PostAsJsonAsync(Base + "/fake/setup", new PluginSetup("https://books.example", ""));
        bodies.Add(await invalid.Content.ReadAsStringAsync());

        bodies.Should().OnlyContain(x => !x.Contains(token));
    }
}
