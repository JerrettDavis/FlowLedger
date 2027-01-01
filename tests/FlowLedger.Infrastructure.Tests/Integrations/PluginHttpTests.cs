using System.Net;
using System.Text;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Outbound;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Tests.Integrations;

/// <summary>
/// The checked plugin transport: every request re-runs the host gate, is sent to exactly the origin the gate approved (never a re-parse of
/// what the user typed), and goes through the pinned-socket guard, which re-resolves the name and refuses a private answer at request time.
/// </summary>
public sealed class PluginHttpTests
{
    private const string Approved = "https://billing.example.com";

    private static readonly PluginDescriptor Ninja = new(
        "invoice-ninja", "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None, "InvoiceNinja-", "invoice-ninja", ["https://invoicing.co"], true);

    private sealed class FakeStore : IIntegrationHostStore
    {
        public Dictionary<string, HostStatus> Decisions { get; } = new(StringComparer.Ordinal);

        public Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct) =>
            Task.FromResult(Decisions.TryGetValue(host, out var s) ? new HostDecision(pluginId, host, s, null, null) : null);

        public Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly ServiceProvider _provider;

        public Rig(bool saas = true, Stub? stub = null, Stub? localStub = null, bool open = false)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SAAS_MODE"] = saas ? "True" : "False",
                ["IntegrationHosts:Mode"] = open ? "Open" : null,
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            DependencyInjection.AddPluginHosts(services, config);
            DependencyInjection.AddPluginHttpClient(services, Ninja.Id);
            services.AddSingleton<IHostAddressResolver>(Resolver);
            services.AddScoped<IIntegrationHostStore>(_ => Store);
            if (stub is not null)
            {
                services.AddHttpClient(PluginHttpClients.Name(Ninja.Id, local: false)).ConfigurePrimaryHttpMessageHandler(() => stub);
            }

            if (localStub is not null)
            {
                services.AddHttpClient(PluginHttpClients.Name(Ninja.Id, local: true)).ConfigurePrimaryHttpMessageHandler(() => localStub);
            }

            _provider = services.BuildServiceProvider();
            Scope = _provider.CreateScope();
        }

        public FakeStore Store { get; } = new();
        public HostProbeTests.FakeResolver Resolver { get; } = new(IPAddress.Parse("10.0.0.5"));
        public IServiceScope Scope { get; }
        public PluginHttp Http => Scope.ServiceProvider.GetRequiredService<PluginHttp>();
        public IHttpClientFactory Clients => Scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();

        public void Dispose()
        {
            Scope.Dispose();
            _provider.Dispose();
        }
    }

    private static HttpRequestMessage Ping() => new(HttpMethod.Get, "/api/v1/ping");

    [Fact]
    public async Task Revoked_host_is_blocked_without_calling_http()
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);
        rig.Store.Decisions[Approved] = HostStatus.Approved;
        (await rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None)).Dispose();
        stub.Requests.Should().ContainSingle();

        rig.Store.Decisions[Approved] = HostStatus.Revoked;
        var act = () => rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginHostBlockedException>();
        stub.Requests.Should().ContainSingle("the gate runs before every request, so a revoked host gets no further call");
        rig.Resolver.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Revoked_host_is_blocked_at_request_time_in_open_mode()
    {
        var stub = new Stub();
        using var rig = new Rig(saas: false, stub: stub, open: true);
        (await rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None)).Dispose();
        stub.Requests.Should().ContainSingle("Open mode lets an unlisted host through");

        rig.Store.Decisions[Approved] = HostStatus.Revoked;
        var act = () => rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginHostBlockedException>();
        stub.Requests.Should().ContainSingle("a revocation wins over Open mode on the very next request");
    }

    [Fact]
    public async Task Unapproved_host_is_blocked_in_saas()
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);

        var act = () => rig.Http.SendAsync(Ninja, "https://unlisted.example.com", false, Ping(), CancellationToken.None);

        await act.Should().ThrowAsync<PluginHostBlockedException>();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Request_goes_to_the_normalised_origin_the_gate_approved()
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);
        rig.Store.Decisions[Approved] = HostStatus.Approved;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/clients?page=2");
        (await rig.Http.SendAsync(Ninja, "HTTPS://Billing.Example.COM./ignored/path", false, request, CancellationToken.None)).Dispose();

        stub.Requests.Should().ContainSingle().Which.RequestUri.Should().Be(new Uri("https://billing.example.com/api/v1/clients?page=2"));
    }

    [Fact]
    public async Task Fullwidth_dot_connects_to_the_same_identity_the_allowlist_matched()
    {
        // Real pinned-socket handler: the name the connect guard resolves must be exactly the normalised official host.
        using var rig = new Rig();

        var act = () => rig.Http.SendAsync(Ninja, "https://invoicing。co", false, Ping(), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        rig.Resolver.Asked.Should().Equal("invoicing.co");
    }

    [Fact]
    public async Task Rebinding_after_approval_blocks_request()
    {
        using var rig = new Rig();
        rig.Store.Decisions[Approved] = HostStatus.Approved;
        rig.Resolver.Answer = [IPAddress.Parse("169.254.169.254")];

        var metadata = () => rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None);
        (await metadata.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("not allowed");

        rig.Resolver.Answer = [IPAddress.Parse("10.0.0.5")];
        var privateNet = () => rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None);
        (await privateNet.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("not allowed");

        rig.Resolver.Asked.Should().Equal("billing.example.com", "billing.example.com");
    }

    [Theory]
    [InlineData("https://evil.example/api/v1/ping")]
    [InlineData("//evil.example/api/v1/ping")]
    [InlineData("api/v1/ping")]
    public async Task Request_cannot_leave_the_approved_origin(string target)
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);
        rig.Store.Decisions[Approved] = HostStatus.Approved;

        var act = () => rig.Http.SendAsync(Ninja, Approved, false, new HttpRequestMessage(HttpMethod.Get, new Uri(target, UriKind.RelativeOrAbsolute)), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Named_client_refuses_a_request_that_skipped_the_gate()
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);

        var client = rig.Clients.CreateClient(PluginHttpClients.Name(Ninja.Id, local: false));
        var act = () => client.GetAsync(Approved + "/api/v1/ping");

        await act.Should().ThrowAsync<PluginHostBlockedException>();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unregistered_plugin_has_no_client()
    {
        using var rig = new Rig();
        var other = Ninja with { Id = "other", ProviderPrefix = "Other-", OfficialHosts = [Approved] };

        var act = () => rig.Http.SendAsync(other, Approved, false, Ping(), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().NotBeOfType<PluginHostBlockedException>();
    }

    [Fact]
    public async Task Response_over_256KB_is_refused()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 300 * 1024), Encoding.UTF8) });
        using var rig = new Rig(stub: stub);
        rig.Store.Decisions[Approved] = HostStatus.Approved;

        var act = () => rig.Http.SendAsync(Ninja, Approved, false, Ping(), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Household_local_address_uses_the_household_pool_self_hosted()
    {
        var stub = new Stub();
        var localStub = new Stub();
        using var rig = new Rig(saas: false, stub: stub, localStub: localStub);

        (await rig.Http.SendAsync(Ninja, "https://192.168.1.20", true, Ping(), CancellationToken.None)).Dispose();

        stub.Requests.Should().BeEmpty();
        var sent = localStub.Requests.Should().ContainSingle().Subject;
        sent.Options.TryGetValue(HomeAssistantWebhookSender.AllowLocalKey, out var allow).Should().BeTrue();
        allow.Should().BeTrue();
    }

    [Fact]
    public async Task Public_requests_never_allow_local_addresses()
    {
        var stub = new Stub();
        using var rig = new Rig(stub: stub);
        rig.Store.Decisions[Approved] = HostStatus.Approved;

        (await rig.Http.SendAsync(Ninja, Approved, true, Ping(), CancellationToken.None)).Dispose();

        stub.Requests.Should().ContainSingle().Which.Options.TryGetValue(HomeAssistantWebhookSender.AllowLocalKey, out var allow).Should().BeTrue();
        allow.Should().BeFalse();
    }

    [Fact]
    public void Plugin_clients_are_pinned_without_redirects_20s_and_256KB()
    {
        using var rig = new Rig();
        foreach (var local in new[] { false, true })
        {
            var name = PluginHttpClients.Name(Ninja.Id, local);
            var handler = rig.Scope.ServiceProvider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
            var sockets = HostProbeTests.Innermost(handler).Should().BeOfType<SocketsHttpHandler>().Subject;
            sockets.AllowAutoRedirect.Should().BeFalse();
            sockets.ConnectCallback.Should().NotBeNull();
            sockets.SslOptions.RemoteCertificateValidationCallback.Should().BeNull();
            var client = rig.Clients.CreateClient(name);
            client.Timeout.Should().Be(TimeSpan.FromSeconds(20));
            client.MaxResponseContentBufferSize.Should().Be(256 * 1024);
        }
    }
}
