using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Infrastructure.Tests.Sync;

/// <summary>
/// ADR 0024 B3 through the real multi-connector sync: a gated tenant reaches no provider (zero calls, nothing metered, nothing written),
/// and an entitled one is metered once per successful billable connector per sync, never for demo or failing connectors.
/// </summary>
[Collection("Integration")]
public sealed class ConnectivityMeteringSyncTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly DateTimeOffset Now = new(2026, 3, 15, 9, 0, 0, TimeSpan.Zero);

    private sealed class CountingProvider(string name, bool demo = false, Exception? failure = null) : IFinancialDataProvider
    {
        public int Calls { get; private set; }

        public string ProviderName => name;

        public ProviderCapabilities Capabilities => ProviderCapabilities.Accounts;

        public ConnectorTraits Traits => demo
            ? ConnectorTraits.PerTenantAccess | ConnectorTraits.ProvisionsLocally | ConnectorTraits.SeedsDemoData
            : ConnectorTraits.ProvisionsLocally | ConnectorTraits.ReportsHoldingsSign;

        public Task<ProviderMemberRef> BeginConnectionAsync(TenantId t, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ProviderMemberRef("m-" + name, name + " bank", ConnectionStatus.Connected));
        }

        public Task<ConnectionStatus> GetConnectionStatusAsync(string m, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(ConnectionStatus.Connected);
        }

        public Task<IReadOnlyList<ProviderAccount>> GetAccountsAsync(string m, CancellationToken ct = default)
        {
            Calls++;
            return failure is not null
                ? throw failure
                : Task.FromResult<IReadOnlyList<ProviderAccount>>([new ProviderAccount(name + "-1", "Acct", "CHECKING", new Money(100m, new Currency("USD")), null, "USD")]);
        }

        public Task<TransactionPage> GetTransactionsAsync(string a, SyncCursor c, int p = 100, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new TransactionPage([], new SyncCursor("c"), false));
        }

        public Task VerifyWebhookAsync(ReadOnlyMemory<byte> b, string s, CancellationToken ct = default) => Task.CompletedTask;

        public Task<ProviderWebhookEvent> ParseWebhookAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Registry(params (ConnectorDescriptor Descriptor, IFinancialDataProvider Provider)[] connectors) : IConnectorRegistry
    {
        public IReadOnlyList<ConnectorDescriptor> Enabled { get; } = connectors.Select(c => c.Descriptor).ToList();

        public bool IsEnabled(ConnectorId id) => Enabled.Any(c => c.Id == id);

        public IFinancialDataProvider Resolve(ConnectorId id) => connectors.First(c => c.Descriptor.Id == id).Provider;
    }

    private sealed class RecordingMeter(Exception? failure = null) : IUsageMeter
    {
        public List<(Guid Tenant, string Provider, DateTimeOffset At)> Recorded { get; } = [];

        public Task RecordActiveAsync(Guid tenant, string provider, DateTimeOffset at, CancellationToken ct)
        {
            if (failure is not null)
            {
                throw failure;
            }

            Recorded.Add((tenant, provider, at));
            return Task.CompletedTask;
        }
    }

    private sealed class Gate(bool allowed) : IProviderSyncGate
    {
        public bool Allowed { get; set; } = allowed;

        public bool Enabled => true;

        public bool Allows(Guid tenant) => Allowed;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private (IFinancialSyncService Service, TestTenantContext Tenant) Build(
        Gate? gate, RecordingMeter meter, params (ConnectorDescriptor, IFinancialDataProvider)[] connectors)
    {
        var tenant = TestTenantContext.New();
        var db = fixture.CreateDbContext(tenant);
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tenancy:LegacyTenantId"] = tenant.TenantId.ToString() })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ITenantContext>(tenant)
            .AddSingleton(db)
            .AddSingleton<ISyncCursorStore>(new EfSyncCursorStore(db, tenant))
            .AddSingleton<IAccountConnectorLinkStore>(new FlowLedger.Infrastructure.Persistence.Repositories.EfAccountConnectorLinkStore(db, tenant))
            .AddSingleton<IConfiguration>(cfg)
            .BuildServiceProvider();
        var multi = new MultiConnectorSyncService(
            services, new Registry(connectors), tenant, cfg, NullLogger<MultiConnectorSyncService>.Instance, meter, new FixedClock(Now));
        return (gate is null ? multi : new EntitlementGatedSyncService(multi, gate, tenant.TenantId), tenant);
    }

    private static (ConnectorDescriptor, IFinancialDataProvider) Connector(CountingProvider provider) =>
        (new ConnectorDescriptor(provider.ProviderName, provider.ProviderName, "Test", SharedCredentials: false, provider.Traits), provider);

    [DockerFact]
    public async Task A_gated_tenant_makes_no_provider_call_meters_nothing_and_writes_nothing()
    {
        var provider = new CountingProvider("Quiltt");
        var meter = new RecordingMeter();
        var (service, tenant) = Build(new Gate(allowed: false), meter, Connector(provider));

        await FluentActions.Awaiting(() => service.SyncAsync()).Should().ThrowAsync<SyncPausedException>();

        provider.Calls.Should().Be(0);
        meter.Recorded.Should().BeEmpty();
        (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(fixture.CreateDbContext(tenant).Accounts)).Should().Be(0);
    }

    [DockerFact]
    public async Task Lapse_then_resubscribe_pauses_then_resumes_and_only_the_entitled_syncs_are_metered()
    {
        var provider = new CountingProvider("Quiltt");
        var meter = new RecordingMeter();
        var gate = new Gate(allowed: true);
        var (service, tenant) = Build(gate, meter, Connector(provider));

        await service.SyncAsync();
        var callsWhileEntitled = provider.Calls;
        gate.Allowed = false;
        await FluentActions.Awaiting(() => service.SyncAsync()).Should().ThrowAsync<SyncPausedException>();
        provider.Calls.Should().Be(callsWhileEntitled, "the paused sync called nothing");
        gate.Allowed = true;
        await service.SyncAsync();

        provider.Calls.Should().BeGreaterThan(callsWhileEntitled);
        meter.Recorded.Should().HaveCount(2).And.OnlyContain(r => r.Tenant == tenant.TenantId && r.Provider == "Quiltt" && r.At == Now);
    }

    [DockerFact]
    public async Task Each_successful_billable_connector_is_metered_but_demo_and_failing_ones_are_not()
    {
        var meter = new RecordingMeter();
        var (service, _) = Build(
            null,
            meter,
            Connector(new CountingProvider("Quiltt")),
            Connector(new CountingProvider("Simulated", demo: true)),
            Connector(new CountingProvider("SimpleFIN", failure: new InvalidOperationException("provider down"))));

        await service.SyncAsync();

        meter.Recorded.Select(r => r.Provider).Should().Equal("Quiltt");
    }

    [DockerFact]
    public async Task A_metering_failure_never_fails_a_sync_that_succeeded()
    {
        var provider = new CountingProvider("Quiltt");
        var (service, _) = Build(null, new RecordingMeter(new InvalidOperationException("directory down")), Connector(provider));

        var result = await service.SyncAsync();

        result.AccountsUpserted.Should().Be(1);
    }
}
