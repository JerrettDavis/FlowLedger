using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Outbound;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>Development host with the tenant directory on (so the host allowlist store exists), a fake plugin that requires the allowlist, a fake probe and a fake resolver.</summary>
public sealed class PluginHostApiFactory : FlowLedgerApiFactory
{
    public const string PluginId = "fakehost";
    public const string Official = "https://official.fakehost.example";
    internal const string DirectoryDatabase = "flowledger_plugin_hosts_directory";

    public FakeProbe Probe { get; } = new();

    public FakeResolver Resolver { get; } = new();

    /// <summary>What the fake plugin's connection reports; tests that change these restore them.</summary>
    public bool PluginEnabled { get; set; } = true;

    public bool PluginCallsPaused { get; set; }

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
            services.AddKeyedScoped<IPluginConnection>(PluginId, (_, _) => new FakeHostConnection(this));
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

    /// <summary>The fake plugin's connection: only its enabled and paused state matter to the host routes.</summary>
    private sealed class FakeHostConnection(PluginHostApiFactory factory) : IPluginConnection
    {
        public bool CallsPaused => factory.PluginCallsPaused;

        public Task<PluginStatus> StatusAsync(CancellationToken ct) => Task.FromResult(factory.PluginEnabled
            ? new PluginStatus(PluginId, true, false, null, null, "NotConnected", null)
            : new PluginStatus(PluginId, false, false, null, null, "Disabled", "Turned off."));

        public Task ConfigureAsync(PluginSetup setup, CancellationToken ct) => throw new NotSupportedException();
        public Task<PluginTestResult> TestAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    public sealed class FakeProbe : IHostProbe
    {
        private int _calls;

        internal HostProbeResult Next { get; set; } = new(true, true, true, false, "The server answered, but not like this plugin's server.");

        /// <summary>Runs while the probe is "awaiting the server", with the host being probed: lets a test make a decision mid-probe.</summary>
        internal Func<string, Task>? During { get; set; }

        /// <summary>Like <see cref="During"/>, with the token the probe was given (a test can wait for the server-owned deadline to fire).</summary>
        internal Func<string, CancellationToken, Task>? Until { get; set; }

        public int Calls => _calls;

        async Task<HostProbeResult> IHostProbe.ProbeAsync(string pluginId, string host, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (During is { } during)
            {
                await during(host);
            }

            if (Until is { } until)
            {
                await until(host, ct);
            }

            return Next;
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

    [Fact]
    public void Decisions_and_connection_saves_share_the_directory_advisory_lock()
    {
        // With the directory on, the no-op lock would silently undo the coordination between a decision and a connection save.
        factory.Services.GetRequiredService<IPluginHostLock>().Should().BeOfType<PostgresPluginHostLock>();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = factory.ConnectionString,
            ["TenantProtection:Directory"] = "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(config);
        using var provider = services.BuildServiceProvider();
        provider.GetService<IIntegrationHostStore>().Should().BeNull();
        provider.GetRequiredService<IPluginHostLock>().Should().BeOfType<NoPluginHostLock>("without the directory nothing can be revoked");
    }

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
    public async Task Concurrent_submissions_of_one_pending_host_send_one_probe()
    {
        const int submitters = 5;
        var host = NewHost();
        var before = factory.Probe.Calls;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Probe.During = async probed =>
        {
            if (probed == host)
            {
                entered.TrySetResult();
                await release.Task;   // the winning probe is still "waiting for the server" while everyone else submits
            }
        };
        var clients = Enumerable.Range(0, submitters).Select(_ => factory.CreateAuthenticatedClient(Guid.NewGuid())).ToList();
        try
        {
            var calls = clients.Select(c => c.PostAsJsonAsync(Requests, new { url = host })).ToList();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Every other submitter gets the stored (in-progress) answer without probing, while the one probe is still running.
            var waiting = calls.ToList();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                for (var done = 0; done < submitters - 1; done++)
                {
                    var finished = await Task.WhenAny(waiting).WaitAsync(timeout.Token);
                    waiting.Remove(finished);
                    var body = await (await finished).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
                    body.GetProperty("status").GetString().Should().Be("Pending");
                    body.GetProperty("probeInProgress").GetBoolean().Should().BeTrue("another submission is probing this host right now");
                }
            }

            release.TrySetResult();
            var winner = await (await waiting.Single()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            winner.GetProperty("probe").ValueKind.Should().Be(JsonValueKind.Object);
            factory.Probe.Calls.Should().Be(before + 1, "the ten-minute cooldown holds across simultaneous submissions");
        }
        finally
        {
            release.TrySetResult();
            factory.Probe.During = null;
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task A_caller_that_aborts_mid_probe_cannot_reset_the_cooldown()
    {
        var host = NewHost();
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var before = factory.Probe.Calls;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Probe.During = async probed =>
        {
            if (probed == host)
            {
                entered.TrySetResult();
                await release.Task;
            }
        };
        try
        {
            using var abort = new CancellationTokenSource();
            var call = tenant.PostAsJsonAsync(Requests, new { url = host }, abort.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            abort.Cancel();   // the probe request has gone out; the caller hangs up (the request's token is now cancelled)
            await Task.Delay(100);
            release.TrySetResult();
            try
            {
                using var _ = await call.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (OperationCanceledException)
            {
                // expected: the caller went away
            }

            // The probe finishes on the server's own budget and its result is recorded, so the cooldown stands.
            JsonElement? recorded = null;
            for (var attempt = 0; attempt < 200 && recorded is null; attempt++)
            {
                var queued = (await Operator().GetFromJsonAsync<JsonElement>(Pending)).EnumerateArray().SingleOrDefault(d => d.GetProperty("host").GetString() == host);
                recorded = queued.ValueKind == JsonValueKind.Object && queued.GetProperty("probe").ValueKind == JsonValueKind.Object ? queued : null;
                if (recorded is null)
                {
                    await Task.Delay(50);
                }
            }

            recorded.Should().NotBeNull("an aborted request must not discard a probe that was already sent");
            (await tenant.PostAsJsonAsync(Requests, new { url = host })).EnsureSuccessStatusCode();
            factory.Probe.Calls.Should().Be(before + 1, "resubmitting right after an abort does not send a second probe");
        }
        finally
        {
            release.TrySetResult();
            factory.Probe.During = null;
        }
    }

    /// <summary>The host's clock, except that the probe's server-owned 60 s deadline fires after 100 ms, so a test can run into it.</summary>
    private sealed class ShortProbeDeadline : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == FlowLedger.Api.Endpoints.PluginHostEndpoints.ProbeBudget ? TimeSpan.FromMilliseconds(100) : dueTime, period);
    }

    [Fact]
    public async Task A_probe_that_runs_into_its_deadline_is_recorded_and_starts_the_cooldown()
    {
        using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(new ShortProbeDeadline())));
        using var tenant = FlowLedgerApiFactory.Authenticate(host.CreateClient(), Guid.NewGuid());
        var server = NewHost();
        var before = factory.Probe.Calls;
        factory.Probe.Until = (probed, token) => probed == server ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        try
        {
            var body = await (await tenant.PostAsJsonAsync(Requests, new { url = server })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("probe").GetProperty("allPassed").GetBoolean().Should().BeFalse("the attempt that timed out is recorded as a failed check");
            body.GetProperty("probeInProgress").GetBoolean().Should().BeFalse("recording the attempt ended the claim");
            var again = await (await tenant.PostAsJsonAsync(Requests, new { url = server })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            again.GetProperty("probeInProgress").GetBoolean().Should().BeFalse("the ten-minute cooldown applies, not the shorter claim lease");
        }
        finally
        {
            factory.Probe.Until = null;
        }

        factory.Probe.Calls.Should().Be(before + 1);
    }

    [Fact]
    public async Task An_all_passing_probe_whose_caller_hung_up_is_still_auto_approved()
    {
        using var auto = factory.WithWebHostBuilder(b => b.UseSetting("IntegrationHosts:AutoApprove", "true"));
        using var tenant = FlowLedgerApiFactory.Authenticate(auto.CreateClient(), Guid.NewGuid());
        var probe = (PluginHostApiFactory.FakeProbe)auto.Services.GetRequiredService<IHostProbe>();
        var server = NewHost();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.Next = new HostProbeResult(true, true, true, true, "ok");
        probe.During = async probed =>
        {
            if (probed == server)
            {
                entered.TrySetResult();
                await release.Task;
            }
        };
        try
        {
            using var abort = new CancellationTokenSource();
            var call = tenant.PostAsJsonAsync(Requests, new { url = server }, abort.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            abort.Cancel();
            await Task.Delay(100);
            release.TrySetResult();
            try
            {
                using var _ = await call.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (OperationCanceledException)
            {
                // expected: the caller went away
            }

            string? status = null;
            for (var attempt = 0; attempt < 200 && status != "Approved"; attempt++)
            {
                status = await HostStatusAsync(server);
                if (status != "Approved")
                {
                    await Task.Delay(50);
                }
            }

            status.Should().Be("Approved", "every check passed: the automatic approval must not depend on the caller staying connected");
        }
        finally
        {
            release.TrySetResult();
            probe.During = null;
            probe.Next = new HostProbeResult(true, true, true, false, "The server answered, but not like this plugin's server.");
        }
    }

    [Fact]
    public async Task A_probe_that_throws_after_sending_keeps_the_cooldown()
    {
        var host = NewHost();
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var before = factory.Probe.Calls;
        factory.Probe.During = probed => probed == host ? throw new InvalidOperationException("probe crashed after sending") : Task.CompletedTask;
        try
        {
            var body = await (await tenant.PostAsJsonAsync(Requests, new { url = host })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("probe").GetProperty("allPassed").GetBoolean().Should().BeFalse("the failed attempt is recorded as a failed check");
            (await tenant.PostAsJsonAsync(Requests, new { url = host })).EnsureSuccessStatusCode();
        }
        finally
        {
            factory.Probe.During = null;
        }

        factory.Probe.Calls.Should().Be(before + 1, "whether or not the server was reached, the attempt starts the cooldown");
    }

    [Fact]
    public async Task A_probe_refused_before_sending_releases_its_claim()
    {
        var host = NewHost();
        using var tenant = factory.CreateAuthenticatedClient(Guid.NewGuid());
        var before = factory.Probe.Calls;
        factory.Probe.During = probed => probed == host ? throw new HostProbeNotSentException("stopped before any request") : Task.CompletedTask;
        try
        {
            (await tenant.PostAsJsonAsync(Requests, new { url = host })).IsSuccessStatusCode.Should().BeFalse();
        }
        finally
        {
            factory.Probe.During = null;
        }

        // Nothing reached the server and nothing was recorded, so the next submission probes straight away.
        var body = await (await tenant.PostAsJsonAsync(Requests, new { url = host })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("probe").ValueKind.Should().Be(JsonValueKind.Object);
        factory.Probe.Calls.Should().Be(before + 2);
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

    [Theory]
    [InlineData("Revoked")]
    [InlineData("Rejected")]
    public async Task Auto_approve_never_overwrites_a_decision_made_while_the_probe_ran(string decision)
    {
        using var auto = factory.WithWebHostBuilder(b => b.UseSetting("IntegrationHosts:AutoApprove", "true"));
        using var tenant = auto.CreateClient();
        tenant.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString());
        var probe = (PluginHostApiFactory.FakeProbe)auto.Services.GetRequiredService<IHostProbe>();
        var host = NewHost();

        // Every automated check passes, but the operator refuses the host while the probe is still waiting for the server.
        probe.Next = new HostProbeResult(true, true, true, true, "ok");
        probe.During = h => SetHostStatusAsync(h, decision);
        try
        {
            var body = await (await tenant.PostAsJsonAsync(Requests, new { url = host })).Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("status").GetString().Should().Be(decision, "the operator's newer refusal wins over the automatic approval");
        }
        finally
        {
            probe.During = null;
            probe.Next = new HostProbeResult(true, true, true, false, "The server answered, but not like this plugin's server.");
        }

        (await HostStatusAsync(host)).Should().Be(decision);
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
        using var app = noDirectory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.RemoveAll<IIntegrationHostStore>()));
        using var tenant = Tenant(app, Guid.NewGuid());
        using var request = await tenant.PostAsJsonAsync("/api/integrations/plugins/fake/hosts", new { url = NewHost() });
        request.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await request.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().Should().Be("unavailable");
        (await tenant.GetAsync("/api/integrations/plugins/fake/hosts")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var household = Tenant(app, FlowLedgerApiFactory.DemoTenantId);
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

    private const string NinjaRequests = "/api/integrations/plugins/invoice-ninja/hosts";

    private WebApplicationFactory<Program> Ninja(bool enabled, bool paused = false) => factory.WithWebHostBuilder(b => b
        .UseSetting("InvoiceNinja:Enabled", enabled ? "true" : "false")
        .UseSetting("InvoiceNinja:CallsPaused", paused ? "true" : "false")
        .UseSetting("Secrets:EncryptionKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 7)).ToArray())));

    private static HttpClient Tenant(WebApplicationFactory<Program> app, Guid tenant)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.ToString());
        return client;
    }

    [Fact]
    public async Task Disabled_plugin_host_routes_are_404_and_nothing_is_probed_or_written()
    {
        // The Invoice Ninja descriptor is registered whether or not InvoiceNinja:Enabled is on; with it off, nothing may happen.
        using var app = Ninja(enabled: false);
        var (tenantId, host) = (Guid.NewGuid(), NewHost());
        using var tenant = Tenant(app, tenantId);
        var before = factory.Probe.Calls;

        (await tenant.PostAsJsonAsync(NinjaRequests, new { url = host })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await tenant.GetAsync(NinjaRequests)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        factory.Probe.Calls.Should().Be(before, "no outbound probe runs for a plugin that is turned off");
        (await HostRowsAsync(host)).Should().Be(0);
        (await RequestRowsAsync(tenantId)).Should().Be(0);
    }

    [Fact]
    public async Task Disabled_connection_of_an_allowlist_plugin_is_404()
    {
        factory.PluginEnabled = false;
        try
        {
            var (tenantId, host) = (Guid.NewGuid(), NewHost());
            using var tenant = factory.CreateAuthenticatedClient(tenantId);
            var before = factory.Probe.Calls;

            (await tenant.PostAsJsonAsync(Requests, new { url = host })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await tenant.GetAsync(Requests)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            factory.Probe.Calls.Should().Be(before);
            (await HostRowsAsync(host)).Should().Be(0);
            (await RequestRowsAsync(tenantId)).Should().Be(0);
        }
        finally
        {
            factory.PluginEnabled = true;
        }
    }

    [Fact]
    public async Task Enabled_plugin_host_request_is_probed_and_listed()
    {
        using var app = Ninja(enabled: true);
        var (tenantId, host) = (Guid.NewGuid(), NewHost());
        using var tenant = Tenant(app, tenantId);
        var before = factory.Probe.Calls;

        using var response = await tenant.PostAsJsonAsync(NinjaRequests, new { url = host });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Pending");
        factory.Probe.Calls.Should().Be(before + 1);
        (await tenant.GetFromJsonAsync<JsonElement>(NinjaRequests)).EnumerateArray().Select(d => d.GetProperty("host").GetString()).Should().Equal(host);
    }

    [Fact]
    public async Task Paused_plugin_refuses_a_host_request_without_probing()
    {
        using var app = Ninja(enabled: true, paused: true);
        var (tenantId, host) = (Guid.NewGuid(), NewHost());
        using var tenant = Tenant(app, tenantId);
        var before = factory.Probe.Calls;

        using var response = await tenant.PostAsJsonAsync(NinjaRequests, new { url = host });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().Should().Be("paused");
        factory.Probe.Calls.Should().Be(before, "InvoiceNinja:CallsPaused stops the validation probe too");
        (await HostRowsAsync(host)).Should().Be(0);
        (await RequestRowsAsync(tenantId)).Should().Be(0);
        (await tenant.GetAsync(NinjaRequests)).StatusCode.Should().Be(HttpStatusCode.OK, "listing is a read and sends nothing");
    }

    private async Task<long> HostRowsAsync(string host)
    {
        var directory = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Database = PluginHostApiFactory.DirectoryDatabase }.ConnectionString;
        await using var conn = new NpgsqlConnection(directory);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM directory.integration_hosts WHERE host = @host", conn);
        cmd.Parameters.AddWithValue("host", host);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private string DirectoryConnectionString =>
        new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Database = PluginHostApiFactory.DirectoryDatabase }.ConnectionString;

    /// <summary>An operator decision written straight to the directory row (as a concurrent decide request would).</summary>
    private async Task SetHostStatusAsync(string host, string status)
    {
        await using var conn = new NpgsqlConnection(DirectoryConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE directory.integration_hosts SET status = @status, decided_utc = now() WHERE host = @host", conn);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("host", host);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1, "the request created the Pending row before probing");
    }

    private async Task<string?> HostStatusAsync(string host)
    {
        await using var conn = new NpgsqlConnection(DirectoryConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status FROM directory.integration_hosts WHERE host = @host", conn);
        cmd.Parameters.AddWithValue("host", host);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    private async Task<long> RequestRowsAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM integration_host_requests WHERE tenant_id = @tenant", conn);
        cmd.Parameters.AddWithValue("tenant", tenant);
        return (long)(await cmd.ExecuteScalarAsync())!;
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
