using FlowLedger.Application.Features.Billing;
using FlowLedger.Integrations.Abstractions;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.Sync;

/// <summary>
/// Whether provider sync is paused for a tenant because its connectivity subscription is inactive (ADR 0024 B3). It answers exactly what
/// <see cref="EntitlementGatedSyncService"/> enforces, so the sync status and connectors API never disagree with what a sync would do:
/// paused only when billing is Enabled, the tenant has a billable connector, and the gate says no.
/// </summary>
internal static class SyncPauseStatus
{
    public static bool IsPaused(IProviderSyncGate gate, IConnectorRegistry registry, IConfiguration configuration, Guid tenant) =>
        gate.Enabled
        && MultiConnectorSyncService.UsableFor(registry, tenant, TenancySettings.Legacy(configuration).LegacyTenantId).Any(c => !c.Traits.HasFlag(ConnectorTraits.SeedsDemoData))
        && !gate.Allows(tenant);
}
