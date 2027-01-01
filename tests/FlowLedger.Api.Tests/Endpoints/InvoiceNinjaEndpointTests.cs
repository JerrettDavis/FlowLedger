using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Plugins;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>Development host with the real Invoice Ninja plugin switched on, an encryption key, and the Invoice Ninja server replaced by a stub.</summary>
public sealed class InvoiceNinjaApiFactory : FlowLedgerApiFactory
{
    public const string Token = "inv-API-TOKEN-7d6c5b4a3f2e";

    public ConcurrentQueue<HttpRequestMessage> Sent { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("InvoiceNinja:Enabled", "true");
        builder.UseSetting("Secrets:EncryptionKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 7)).ToArray()));
        builder.ConfigureServices(services =>
        {
            foreach (var local in new[] { false, true })
            {
                services.AddHttpClient(local ? "plugin:invoice-ninja:local" : "plugin:invoice-ninja").ConfigurePrimaryHttpMessageHandler(() => new FakeNinja(this));
            }
        });
    }

    private sealed class FakeNinja(InvoiceNinjaApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            factory.Sent.Enqueue(request);
            var ok = request.Headers.TryGetValues("X-API-TOKEN", out var token) && token.Single() == Token;
            var response = ok
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"company_name":"Example Co","user_name":"Test User"}""", Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"Invalid token"}""", Encoding.UTF8, "application/json") };
            return Task.FromResult(response);
        }
    }
}

/// <summary>
/// The generic plugin routes against the real <c>InvoiceNinjaConnection</c>: tenant isolation for all five routes (the manifest lists them as
/// Written, with this class as their dedicated probe) and the write-only token.
/// </summary>
[Collection("ApiIntegration")]
public sealed class InvoiceNinjaEndpointTests(InvoiceNinjaApiFactory factory)
{
    private const string Base = "/api/integrations/plugins";
    private const string Ninja = Base + "/invoice-ninja";

    private static PluginSetup Official(string token = InvoiceNinjaApiFactory.Token) => new("https://invoicing.co", token);

    [Fact]
    public async Task Tenant_B_cannot_see_test_or_disconnect_tenant_A_connection()
    {
        using var a = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var b = factory.CreateAuthenticatedClient(Guid.NewGuid());
        (await a.PostAsJsonAsync(Ninja + "/setup", Official())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var sentByA = factory.Sent.Count;

        var bStatus = await b.GetFromJsonAsync<JsonElement>(Ninja + "/status");
        bStatus.GetProperty("state").GetString().Should().Be("NotConnected");
        bStatus.GetProperty("company").ValueKind.Should().Be(JsonValueKind.Null);
        var bList = await b.GetFromJsonAsync<JsonElement>(Base + "/");
        var bNinja = bList.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "invoice-ninja");
        bNinja.GetProperty("enabled").GetBoolean().Should().BeTrue();
        bNinja.GetProperty("connected").GetBoolean().Should().BeFalse();
        var bTest = await (await b.PostAsync(Ninja + "/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        bTest.GetProperty("ok").GetBoolean().Should().BeFalse();
        (await b.PostAsync(Ninja + "/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        factory.Sent.Count.Should().Be(sentByA, "nothing tenant B did may reach Invoice Ninja with A's token");

        var aStatus = await a.GetFromJsonAsync<JsonElement>(Ninja + "/status");
        aStatus.GetProperty("state").GetString().Should().Be("Connected");
        aStatus.GetProperty("company").GetString().Should().Be("Example Co");
        var aTest = await (await a.PostAsync(Ninja + "/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        aTest.GetProperty("ok").GetBoolean().Should().BeTrue();
        var aList = await a.GetFromJsonAsync<JsonElement>(Base + "/");
        aList.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "invoice-ninja").GetProperty("connected").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Two_logins_in_one_tenant_each_have_their_own_connection()
    {
        var tenant = Guid.NewGuid();
        using var first = factory.CreateAuthenticatedClient(tenant);
        first.DefaultRequestHeaders.Add("X-Login-Id", Guid.NewGuid().ToString());
        using var second = factory.CreateAuthenticatedClient(tenant);
        second.DefaultRequestHeaders.Add("X-Login-Id", Guid.NewGuid().ToString());
        (await first.PostAsJsonAsync(Ninja + "/setup", Official())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var sentByFirst = factory.Sent.Count;

        var secondStatus = await second.GetFromJsonAsync<JsonElement>(Ninja + "/status");
        secondStatus.GetProperty("state").GetString().Should().Be("NotConnected", "the second login has not connected anything");
        secondStatus.GetProperty("company").ValueKind.Should().Be(JsonValueKind.Null);
        var secondTest = await (await second.PostAsync(Ninja + "/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        secondTest.GetProperty("ok").GetBoolean().Should().BeFalse();
        (await second.PostAsync(Ninja + "/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        factory.Sent.Count.Should().Be(sentByFirst, "nothing the second login did may reach Invoice Ninja with the first login's token");

        var firstStatus = await first.GetFromJsonAsync<JsonElement>(Ninja + "/status");
        firstStatus.GetProperty("state").GetString().Should().Be("Connected", "the second login's disconnect must not touch the first login's row");
        (await (await first.PostAsync(Ninja + "/test", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean().Should().BeTrue();

        // The second login connects its own row; disconnecting it leaves the first login connected.
        (await second.PostAsJsonAsync(Ninja + "/setup", Official())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await second.PostAsync(Ninja + "/disconnect", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await second.GetFromJsonAsync<JsonElement>(Ninja + "/status")).GetProperty("state").GetString().Should().Be("NotConnected");
        (await first.GetFromJsonAsync<JsonElement>(Ninja + "/status")).GetProperty("state").GetString().Should().Be("Connected");
        (await first.PostAsync(Ninja + "/disconnect", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Responses_never_contain_the_token()
    {
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var bodies = new List<string>();

        async Task Keep(Task<HttpResponseMessage> call)
        {
            using var response = await call;
            bodies.Add($"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        await Keep(client.PostAsJsonAsync(Ninja + "/setup", Official()));
        await Keep(client.GetAsync(Ninja + "/status"));
        await Keep(client.PostAsync(Ninja + "/test", null));
        await Keep(client.GetAsync(Base + "/"));
        await Keep(client.PostAsJsonAsync(Ninja + "/setup", Official(InvoiceNinjaApiFactory.Token + "-wrong")));   // 403 from the server
        await Keep(client.PostAsJsonAsync(Ninja + "/setup", Official(InvoiceNinjaApiFactory.Token + " x")));       // whitespace
        await Keep(client.PostAsJsonAsync(Ninja + "/setup", new PluginSetup("https://unlisted.example.com", InvoiceNinjaApiFactory.Token)));
        await Keep(client.PostAsync(Ninja + "/disconnect", null));
        await Keep(client.GetAsync(Ninja + "/status"));

        bodies.Should().HaveCount(9).And.OnlyContain(x => !x.Contains(InvoiceNinjaApiFactory.Token));
        bodies[4].Should().StartWith("422").And.Contain("Invoice Ninja rejected this token.");
        bodies[5].Should().StartWith("422");
        bodies[6].Should().StartWith("422");
        bodies[8].Should().Contain("delete the API token in Invoice Ninja");
    }

    [Fact]
    public async Task Only_the_household_owner_may_use_a_local_server()
    {
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var household = factory.CreateAuthenticatedClient(FlowLedgerApiFactory.DemoTenantId);

        (await tenant.PostAsJsonAsync(Ninja + "/setup", new PluginSetup("http://192.168.1.20", InvoiceNinjaApiFactory.Token))).StatusCode
            .Should().Be(HttpStatusCode.UnprocessableEntity);
        (await household.PostAsJsonAsync(Ninja + "/setup", new PluginSetup("http://192.168.1.20", InvoiceNinjaApiFactory.Token))).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        factory.Sent.Should().Contain(r => r.RequestUri == new Uri("http://192.168.1.20/api/v1/ping"));
        (await household.PostAsync(Ninja + "/disconnect", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Status_tells_only_the_self_hosted_household_owner_that_a_local_server_is_allowed()
    {
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var household = factory.CreateAuthenticatedClient(FlowLedgerApiFactory.DemoTenantId);

        (await household.GetFromJsonAsync<JsonElement>(Ninja + "/status")).GetProperty("localNetworkAllowed").GetBoolean().Should().BeTrue();
        (await tenant.GetFromJsonAsync<JsonElement>(Ninja + "/status")).GetProperty("localNetworkAllowed").GetBoolean().Should().BeFalse();
        (await household.GetFromJsonAsync<JsonElement>(Base + "/")).EnumerateArray().Single(p => p.GetProperty("id").GetString() == "invoice-ninja")
            .GetProperty("localNetworkAllowed").GetBoolean().Should().BeTrue();
        (await tenant.GetFromJsonAsync<JsonElement>(Base + "/")).EnumerateArray().Single(p => p.GetProperty("id").GetString() == "invoice-ninja")
            .GetProperty("localNetworkAllowed").GetBoolean().Should().BeFalse();

        // A hosted (SAAS_MODE) installation never offers it, not even to the household tenant.
        using var hosted = factory.WithWebHostBuilder(b => b.UseSetting("SAAS_MODE", "true"));
        using var hostedHousehold = FlowLedgerApiFactory.Authenticate(hosted.CreateClient(), FlowLedgerApiFactory.DemoTenantId);
        (await hostedHousehold.GetFromJsonAsync<JsonElement>(Ninja + "/status")).GetProperty("localNetworkAllowed").GetBoolean().Should().BeFalse();
    }
}
