using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Outbound;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>Development host with the tenant directory on (so the host allowlist store exists), a fake plugin that requires the allowlist, a fake probe and a fake resolver.</summary>
public sealed class PluginHostApiFactory : FlowLedgerApiFactory
{
    public const string PluginId = "fakehost";
    public const string Official = "https://official.fakehost.example";
    private const string DirectoryDatabase = "flowledger_plugin_hosts_directory";

    public FakeProbe Probe { get; } = new();

    public FakeResolver Resolver { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        EnsureDirectoryDatabase();
        builder.UseSetting("TenantProtection:Directory", "true");
        builder.UseSetting("TenantProtection:DirectoryKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 41)).ToArray()));
        builder.UseSetting("ConnectionStrings:directory", new NpgsqlConnectionStringBuilder(ConnectionString) { Database = DirectoryDatabase }.ConnectionString);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IIntegrationPlugin, FakeHostPlugin>();
            services.AddSingleton<IHostProbe>(Probe);
            services.AddSingleton<IHostAddressResolver>(Resolver);
            FlowLedger.Infrastructure.DependencyInjection.AddPluginHttpClient(services, PluginId);
        });
    }

    private void EnsureDirectoryDatabase()
    {
        using var admin = new NpgsqlConnection(ConnectionString);
        admin.Open();
        using var exists = new NpgsqlCommand($"SELECT 1 FROM pg_database WHERE datname = '{DirectoryDatabase}'", admin);
        if (exists.ExecuteScalar() is null)
        {
            using var create = new NpgsqlCommand($"CREATE DATABASE {DirectoryDatabase}", admin);
            create.ExecuteNonQuery();
        }
    }

    internal sealed class FakeHostPlugin : IIntegrationPlugin
    {
        public PluginDescriptor Descriptor { get; } = new(
            PluginId, "Fake Hosted Books", PluginAuthKind.ApiToken, PluginCapabilities.None, "FakeHost-", "fake-host", [Official], true);
    }

    public sealed class FakeProbe : IHostProbe
    {
        private int _calls;

        internal HostProbeResult Next { get; set; } = new(true, true, true, false, "The server answered, but not like this plugin's server.");

        public int Calls => _calls;

        Task<HostProbeResult> IHostProbe.ProbeAsync(string pluginId, string host, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Next);
        }
    }

    public sealed class FakeResolver : IHostAddressResolver
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Asked { get; } = new();

        public IPAddress[] Answer { get; set; } = [IPAddress.Parse("10.0.0.5")];

        Task<IPAddress[]> IHostAddressResolver.ResolveAsync(string host, CancellationToken ct)
        {
            Asked.Enqueue(host);
            return Task.FromResult(Answer);
        }
    }
}

[Collection("ApiIntegration")]
public sealed class PluginHostEndpointTests(PluginHostApiFactory factory, PluginApiFactory noDirectory)
{
    private const string Requests = "/api/integrations/plugins/" + PluginHostApiFactory.PluginId + "/hosts";
    private const string Pending = "/api/integrations/hosts/pending";
    private const string Decide = "/api/integrations/hosts/decide";

    private static string NewHost() => $"https://books-{Guid.NewGuid():N}.example.com";

    private HttpClient Operator() => factory.CreateAuthenticatedClient(FlowLedgerApiFactory.DemoTenantId);

    private async Task<HttpResponseMessage> DecideAsync(string host, string status, string? reason = null) =>
        await Operator().PostAsJsonAsync(Decide, new { pluginId = PluginHostApiFactory.PluginId, host, status, reason });

    [Fact]
    public async Task Operator_only_can_decide()
    {
        var host = NewHost();
        using (var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid()))
        {
            (await tenant.PostAsJsonAsync(Requests, new { url = host })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await tenant.PostAsJsonAsync(Decide, new { pluginId = PluginHostApiFactory.PluginId, host, status = "Approved" })).StatusCode
                .Should().Be(HttpStatusCode.Forbidden);
            (await tenant.GetAsync(Pending)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using (var anonymous = factory.CreateClient())
        {
            (await anonymous.PostAsJsonAsync(Decide, new { pluginId = PluginHostApiFactory.PluginId, host, status = "Approved" })).StatusCode
                .Should().Be(HttpStatusCode.Unauthorized);
            (await anonymous.GetAsync(Pending)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var queue = await Operator().GetFromJsonAsync<JsonElement>(Pending);
        queue.EnumerateArray().Select(d => d.GetProperty("host").GetString()).Should().Contain(host);

        using var decided = await DecideAsync(host, "Approved", "Looks like a real Invoice Ninja");
        decided.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Operator().GetFromJsonAsync<JsonElement>(Pending)).EnumerateArray().Select(d => d.GetProperty("host").GetString()).Should().NotContain(host);
    }

    [Fact]
    public async Task Decide_rejects_bad_input_with_a_field_error()
    {
        (await DecideAsync(NewHost(), "Official")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await DecideAsync(NewHost(), "Pending")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await DecideAsync(NewHost(), "nonsense")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await DecideAsync(PluginHostApiFactory.Official, "Revoked")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "the seed cannot be removed by an operator");
        (await DecideAsync("https://127.0.0.1", "Approved")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await Operator().PostAsJsonAsync(Decide, new { pluginId = "nope", host = NewHost(), status = "Approved" })).StatusCode
            .Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public void Request_is_rate_limited()
    {
        var endpoints = factory.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).ToList();
        foreach (var name in new[] { "RequestPluginHost", "DecidePluginHost" })
        {
            var endpoint = endpoints.Single(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == name);
            endpoint.Metadata.GetOrderedMetadata<EnableRateLimitingAttribute>().Select(a => a.PolicyName).Should().Contain("write");
        }
    }

    [Fact]
    public async Task Request_is_capped_per_tenant()
    {
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        for (var i = 0; i < IntegrationHostLimits.MaxPendingPerTenant; i++)
        {
            (await tenant.PostAsJsonAsync(Requests, new { url = NewHost() })).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var over = await tenant.PostAsJsonAsync(Requests, new { url = NewHost() });
        over.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await over.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty("baseUrl", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Request_runs_the_probe_and_stores_its_result_but_stays_pending()
    {
        var host = NewHost();
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var before = factory.Probe.Calls;

        var body = await (await tenant.PostAsJsonAsync(Requests, new { url = host.ToUpperInvariant() + "/some/path" })).Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("host").GetString().Should().Be(host);
        body.GetProperty("status").GetString().Should().Be("Pending");
        body.GetProperty("probe").GetProperty("reachable").GetBoolean().Should().BeTrue();
        body.GetProperty("probe").GetProperty("fingerprint").GetBoolean().Should().BeFalse();
        factory.Probe.Calls.Should().Be(before + 1);

        var queued = (await Operator().GetFromJsonAsync<JsonElement>(Pending)).EnumerateArray().Single(d => d.GetProperty("host").GetString() == host);
        queued.GetProperty("probe").GetProperty("tlsValid").GetBoolean().Should().BeTrue("the operator sees the automated results");

        // Asking again within the probe interval does not probe again.
        (await tenant.PostAsJsonAsync(Requests, new { url = host })).EnsureSuccessStatusCode();
        factory.Probe.Calls.Should().Be(before + 1);
    }

    [Fact]
    public async Task Official_host_request_is_official_without_a_probe()
    {
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var before = factory.Probe.Calls;

        var body = await (await tenant.PostAsJsonAsync(Requests, new { url = PluginHostApiFactory.Official })).Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("status").GetString().Should().Be("Official");
        factory.Probe.Calls.Should().Be(before);
    }

    [Fact]
    public async Task Auto_approve_needs_the_setting_and_every_check()
    {
        using var auto = factory.WithWebHostBuilder(b => b.UseSetting("IntegrationHosts:AutoApprove", "true"));
        using var tenant = auto.CreateClient();
        tenant.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString());
        var probe = (PluginHostApiFactory.FakeProbe)auto.Services.GetRequiredService<IHostProbe>();

        probe.Next = new HostProbeResult(true, true, true, false, "not the fingerprint");
        var failing = await (await tenant.PostAsJsonAsync(Requests, new { url = NewHost() })).Content.ReadFromJsonAsync<JsonElement>();
        failing.GetProperty("status").GetString().Should().Be("Pending");

        probe.Next = new HostProbeResult(true, true, true, true, "ok");
        try
        {
            var passing = await (await tenant.PostAsJsonAsync(Requests, new { url = NewHost() })).Content.ReadFromJsonAsync<JsonElement>();
            passing.GetProperty("status").GetString().Should().Be("Approved");
        }
        finally
        {
            probe.Next = new HostProbeResult(true, true, true, false, "The server answered, but not like this plugin's server.");
        }

        // Without the setting the same all-pass probe leaves the host for the operator.
        factory.Probe.Next = new HostProbeResult(true, true, true, true, "ok");
        try
        {
            using var plain = factory.CreateAuthenticatedClient(Guid.NewGuid());
            var held = await (await plain.PostAsJsonAsync(Requests, new { url = NewHost() })).Content.ReadFromJsonAsync<JsonElement>();
            held.GetProperty("status").GetString().Should().Be("Pending");
        }
        finally
        {
            factory.Probe.Next = new HostProbeResult(true, true, true, false, "The server answered, but not like this plugin's server.");
        }
    }

    [Fact]
    public async Task Tenant_cannot_see_other_tenants_requests()
    {
        var (hostA, hostB) = (NewHost(), NewHost());
        using var a = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var b = factory.CreateAuthenticatedClient(Guid.NewGuid());
        (await a.PostAsJsonAsync(Requests, new { url = hostA })).EnsureSuccessStatusCode();
        (await b.PostAsJsonAsync(Requests, new { url = hostB })).EnsureSuccessStatusCode();

        (await a.GetFromJsonAsync<JsonElement>(Requests)).EnumerateArray().Select(d => d.GetProperty("host").GetString()).Should().Equal(hostA);
        (await b.GetFromJsonAsync<JsonElement>(Requests)).EnumerateArray().Select(d => d.GetProperty("host").GetString()).Should().Equal(hostB);
    }

    [Fact]
    public async Task Revoke_marks_connections_needs_attention_and_keeps_data()
    {
        var host = NewHost();
        var other = NewHost();
        var owner = Guid.NewGuid();
        var bystander = Guid.NewGuid();
        var connection = await SeedConnectionAsync(owner, "FakeHost-" + Guid.NewGuid().ToString("N"), host);
        var otherHost = await SeedConnectionAsync(bystander, "FakeHost-" + Guid.NewGuid().ToString("N"), other);
        var otherPlugin = await SeedConnectionAsync(bystander, "QuickBooks-" + Guid.NewGuid().ToString("N"), host);
        var link = await SeedLinkAsync(owner);

        (await DecideAsync(host, "Approved")).EnsureSuccessStatusCode();
        using var revoked = await DecideAsync(host, "Revoked", "The server started phishing");

        revoked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await revoked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionsMarked").GetInt32().Should().Be(1);

        var row = await ReadConnectionAsync(connection);
        row.Status.Should().Be("NeedsAttention");
        row.IssueKind.Should().Be("Disconnected");
        row.RequiresUserAction.Should().BeTrue();
        row.Secrets.Should().Be("sealed-secret-blob", "revocation never deletes the stored credentials");
        (await ReadConnectionAsync(otherHost)).IssueKind.Should().BeNull();
        (await ReadConnectionAsync(otherPlugin)).IssueKind.Should().BeNull("only the plugin whose host was revoked is affected");
        (await LinkExistsAsync(link)).Should().BeTrue("links and data are kept");

        // The owning tenant sees the issue on its connections and gets the connection-attention alert.
        using var tenant = factory.CreateAuthenticatedClient(owner);
        var mine = (await tenant.GetFromJsonAsync<JsonElement>("/api/integrations/connections")).EnumerateArray().Single();
        mine.GetProperty("issue").GetProperty("requiresUserAction").GetBoolean().Should().BeTrue();
        (await tenant.GetFromJsonAsync<JsonElement>("/api/home-assistant/preview")).EnumerateArray()
            .Select(e => e.GetProperty("kind").GetString()).Should().Contain("connection_attention");
        using var bystanderClient = factory.CreateAuthenticatedClient(bystander);
        (await bystanderClient.GetFromJsonAsync<JsonElement>("/api/home-assistant/preview")).EnumerateArray()
            .Select(e => e.GetProperty("kind").GetString()).Should().NotContain("connection_attention");
    }

    [Fact]
    public async Task Rebinding_after_approval_blocks_request()
    {
        var host = NewHost();
        (await DecideAsync(host, "Approved")).EnsureSuccessStatusCode();
        var plugin = factory.Services.GetRequiredService<IPluginRegistry>().Find(PluginHostApiFactory.PluginId)!;
        var name = new Uri(host).Host;

        // The approved name now resolves to a private address: the pinned socket refuses it at request time.
        factory.Resolver.Answer = [IPAddress.Parse("10.0.0.5")];
        using (var scope = factory.Services.CreateScope())
        {
            var http = scope.ServiceProvider.GetRequiredService<PluginHttp>();
            var act = () => http.SendAsync(plugin, host, false, new HttpRequestMessage(HttpMethod.Get, "/api/v1/ping"), CancellationToken.None);
            await act.Should().ThrowAsync<HttpRequestException>();
        }

        factory.Resolver.Asked.Should().Contain(name);

        // Once revoked, the gate refuses before any lookup or socket.
        (await DecideAsync(host, "Revoked")).EnsureSuccessStatusCode();
        var asked = factory.Resolver.Asked.Count(h => h == name);
        using (var scope = factory.Services.CreateScope())
        {
            var http = scope.ServiceProvider.GetRequiredService<PluginHttp>();
            var act = () => http.SendAsync(plugin, host, false, new HttpRequestMessage(HttpMethod.Get, "/api/v1/ping"), CancellationToken.None);
            await act.Should().ThrowAsync<PluginHostBlockedException>();
        }

        factory.Resolver.Asked.Count(h => h == name).Should().Be(asked);
    }

    [Fact]
    public async Task Without_the_directory_store_host_routes_are_unavailable()
    {
        using var tenant = noDirectory.CreateAuthenticatedClient(Guid.NewGuid());
        using var request = await tenant.PostAsJsonAsync("/api/integrations/plugins/fake/hosts", new { url = NewHost() });
        request.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await request.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().Should().Be("unavailable");
        (await tenant.GetAsync("/api/integrations/plugins/fake/hosts")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var household = noDirectory.CreateAuthenticatedClient(FlowLedgerApiFactory.DemoTenantId);
        (await household.GetAsync(Pending)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await household.PostAsJsonAsync(Decide, new { pluginId = "fake", host = NewHost(), status = "Approved" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Unknown_plugin_or_one_without_allowlist_is_404()
    {
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        (await tenant.PostAsJsonAsync("/api/integrations/plugins/nope/hosts", new { url = NewHost() })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await tenant.GetAsync("/api/integrations/plugins/nope/hosts")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private sealed record ConnectionRow(string Status, string? IssueKind, bool RequiresUserAction, string? Secrets);

    private async Task<Guid> SeedConnectionAsync(Guid tenant, string provider, string host)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO provider_connections (id, tenant_id, provider_name, member_provider_id, institution, status, created_at, updated_at, bridge_secrets) " +
            "VALUES (@id, @tenant, @provider, @host, 'Acme Books', 'Connected', now(), now(), 'sealed-secret-blob')", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("provider", provider);
        cmd.Parameters.AddWithValue("host", host);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<ConnectionRow> ReadConnectionAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status, issue_kind, issue_requires_user_action, bridge_secrets FROM provider_connections WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new ConnectionRow(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    private async Task<Guid> SeedLinkAsync(Guid tenant)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO external_links (id, tenant_id, plugin_id, scope, remote_kind, remote_id, local_kind, local_id, linked_at) " +
            "VALUES (@id, @tenant, @plugin, 'company-1', 'invoice', 'inv-1', 'transaction', @local, now())", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("plugin", PluginHostApiFactory.PluginId);
        cmd.Parameters.AddWithValue("local", Guid.NewGuid());
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<bool> LinkExistsAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM external_links WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())! == 1;
    }
}
