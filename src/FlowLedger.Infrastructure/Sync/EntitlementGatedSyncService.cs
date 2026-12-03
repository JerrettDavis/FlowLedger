using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.Observability;

namespace FlowLedger.Infrastructure.Sync;

/// <summary>
/// Outermost sync decorator for ADR 0024 B3. When billing is Enabled and the tenant's connectivity subscription is not active it refuses
/// the sync with <see cref="SyncPausedException"/> BEFORE anything else runs: no provider call, no call-budget spend, no cursor or
/// outbox write. The refusal is a status, not a failure. Existing data stays readable and exportable (only provider calls are gated).
/// Wired only for tenants that have a real, billable connector, and not at all while billing is Disabled.
/// </summary>
internal sealed class EntitlementGatedSyncService(IFinancialSyncService inner, IProviderSyncGate gate, Guid tenant) : IFinancialSyncService
{
    // Connecting a demo/simulated member makes no provider call that costs anything; linking real providers is gated at the endpoints.
    public Task<string> ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);

    public Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        if (!gate.Allows(tenant))
        {
            FlowLedgerTelemetry.RecordSync("paused");
            throw new SyncPausedException();
        }

        return inner.SyncAsync(ct);
    }
}
