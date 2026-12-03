using System.Net;
using System.Text;
using FlowLedger.Application.Features.Billing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FlowLedger.Api.Tests;

/// <summary>
/// ADR 0024 B3 host: the default test host with Quiltt enabled against a stub HTTP handler that counts requests (no network) and a switchable
/// connectivity gate standing in for the stored subscription. The gate reports Enabled, so the gating filters and decorators are the real ones.
/// </summary>
public sealed class ConnectivityGateApiFactory : FlowLedgerApiFactory
{
    /// <summary>Requests the stubbed Quiltt API received. A paused tenant must leave this at zero.</summary>
    public int QuilttRequests => Volatile.Read(ref _quilttRequests);

    private int _quilttRequests;

    /// <summary>The switch the tests flip to lapse or resubscribe the tenant.</summary>
    internal SwitchableGate Gate { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Quiltt:Enabled", "true");
        builder.UseSetting("Quiltt:Environment", "sandbox");
        builder.UseSetting("Quiltt:ApiKeySecret", "quiltt-test-secret");
        builder.UseSetting("Quiltt:ConnectorId", "con_test");
        builder.ConfigureServices(services =>
        {
            services.AddHttpClient("QuilttApiClient").ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(this));
            services.RemoveAll<IProviderSyncGate>();
            services.AddSingleton<IProviderSyncGate>(Gate);
        });
    }

    internal sealed class SwitchableGate : IProviderSyncGate
    {
        private volatile bool _allowed = true;

        public bool Allowed
        {
            get => _allowed;
            set => _allowed = value;
        }

        public bool Enabled => true;

        public bool Allows(Guid tenant) => _allowed;
    }

    private sealed class CountingHandler(ConnectivityGateApiFactory owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner._quilttRequests);
            const string json = """{"token":"token-prof_1","userId":"prof_1","expiresAt":"2099-01-01T00:00:00+00:00"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}

/// <summary>The default test host (Simulated primary, so its signed webhook route works) with only the connectivity gate replaced by a switchable one.</summary>
public sealed class PausedWebhookApiFactory : FlowLedgerApiFactory
{
    internal ConnectivityGateApiFactory.SwitchableGate Gate { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProviderSyncGate>();
            services.AddSingleton<IProviderSyncGate>(Gate);
        });
    }
}
