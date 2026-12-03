using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.TestSupport.Builders;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Sync;

/// <summary>ADR 0024 B3: the outermost sync decorator. Gated tenants make no provider call and spend no budget; billing Disabled is the old behaviour.</summary>
public sealed class EntitlementGatedSyncServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeSync : IFinancialSyncService
    {
        public int SyncCalls { get; private set; }

        public int ConnectCalls { get; private set; }

        public Task<string> ConnectAsync(CancellationToken ct = default)
        {
            ConnectCalls++;
            return Task.FromResult("m");
        }

        public Task<SyncResult> SyncAsync(CancellationToken ct = default)
        {
            SyncCalls++;
            return Task.FromResult(SyncResultBuilder.A().WithAccountsUpserted(1).Build());
        }
    }

    private sealed class SwitchGate(bool enabled, bool allowed) : IProviderSyncGate
    {
        public bool Allowed { get; set; } = allowed;

        public bool Enabled => enabled;

        public bool Allows(Guid tenant) => !enabled || Allowed;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task A_gated_tenant_is_paused_and_the_inner_service_is_never_called()
    {
        var inner = new FakeSync();
        var svc = new EntitlementGatedSyncService(inner, new SwitchGate(enabled: true, allowed: false), Guid.NewGuid());

        var act = () => svc.SyncAsync();

        (await act.Should().ThrowAsync<SyncPausedException>()).Which.Message.Should().Be("paused: connectivity subscription inactive");
        inner.SyncCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_gated_tenant_does_not_reach_the_cost_guard_so_no_interval_lookup_lock_or_in_flight_slot_is_used()
    {
        var tenant = Guid.NewGuid();
        var inner = new FakeSync();
        var lookups = 0;
        var guarded = new GuardedSyncService(inner, tenant, TimeSpan.FromMinutes(30), _ => { lookups++; return Task.FromResult<DateTimeOffset?>(null); }, new Clock(Now));
        var svc = new EntitlementGatedSyncService(guarded, new SwitchGate(enabled: true, allowed: false), tenant);

        await FluentActions.Awaiting(() => svc.SyncAsync()).Should().ThrowAsync<SyncPausedException>();

        lookups.Should().Be(0);
        inner.SyncCalls.Should().Be(0);
        GuardedSyncService.InFlight.Contains(tenant).Should().BeFalse();
    }

    [Fact]
    public async Task An_entitled_tenant_syncs_normally()
    {
        var inner = new FakeSync();
        var svc = new EntitlementGatedSyncService(inner, new SwitchGate(enabled: true, allowed: true), Guid.NewGuid());

        var result = await svc.SyncAsync();

        result.AccountsUpserted.Should().Be(1);
        inner.SyncCalls.Should().Be(1);
    }

    [Fact]
    public async Task Pausing_is_per_call_so_a_lapse_and_a_resubscribe_take_effect_on_the_next_sync()
    {
        var inner = new FakeSync();
        var gate = new SwitchGate(enabled: true, allowed: true);
        var svc = new EntitlementGatedSyncService(inner, gate, Guid.NewGuid());

        await svc.SyncAsync();
        gate.Allowed = false;
        await FluentActions.Awaiting(() => svc.SyncAsync()).Should().ThrowAsync<SyncPausedException>();
        await FluentActions.Awaiting(() => svc.SyncAsync()).Should().ThrowAsync<SyncPausedException>();
        gate.Allowed = true;
        await svc.SyncAsync();

        inner.SyncCalls.Should().Be(2, "only the two entitled syncs reached the provider side");
    }

    [Fact]
    public async Task Connect_is_not_gated_here_because_real_provider_links_are_gated_at_the_endpoints()
    {
        var inner = new FakeSync();
        var svc = new EntitlementGatedSyncService(inner, new SwitchGate(enabled: true, allowed: false), Guid.NewGuid());

        (await svc.ConnectAsync()).Should().Be("m");

        inner.ConnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task The_open_gate_used_when_billing_is_Disabled_changes_nothing()
    {
        var inner = new FakeSync();
        var svc = new EntitlementGatedSyncService(inner, new OpenProviderSyncGate(), Guid.NewGuid());

        await svc.SyncAsync();

        inner.SyncCalls.Should().Be(1);
    }

    [Fact]
    public void Pause_status_is_false_when_billing_is_Disabled_whatever_the_connectors()
    {
        SyncPauseStatus.IsPaused(new OpenProviderSyncGate(), new NoConnectors(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Guid.NewGuid())
            .Should().BeFalse();
    }

    private sealed class NoConnectors : FlowLedger.Integrations.Abstractions.IConnectorRegistry
    {
        public IReadOnlyList<FlowLedger.Integrations.Abstractions.ConnectorDescriptor> Enabled => [];

        public bool IsEnabled(FlowLedger.SharedKernel.ConnectorId connectorId) => false;

        public FlowLedger.Integrations.Abstractions.IFinancialDataProvider Resolve(FlowLedger.SharedKernel.ConnectorId connectorId) =>
            throw new InvalidOperationException();
    }
}
