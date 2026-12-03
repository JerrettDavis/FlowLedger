namespace FlowLedger.Application.Features.Billing;

/// <summary>The one wording of "sync is paused because the connectivity subscription is not active", shared by the API, the Worker and the UI.</summary>
internal static class ProviderSyncPause
{
    /// <summary>The status text surfaced by sync status, the connectors page and skipped-sync logs.</summary>
    public const string Reason = "paused: connectivity subscription inactive";

    /// <summary>Machine-readable code of the structured response for a new provider link that needs a subscription.</summary>
    public const string SubscriptionRequiredCode = "subscription_required";
}


/// <summary>
/// Whether a tenant may make provider calls (ADR 0024 B3). Unlike <see cref="IEntitlementService"/> it takes the tenant explicitly, so the
/// Worker and the webhook job (no HTTP request) can ask it too. Existing data is never affected: only calls out to providers are gated.
/// </summary>
internal interface IProviderSyncGate
{
    /// <summary>False when <c>Billing:Mode</c> is Disabled: nothing is gated and nothing else here is consulted.</summary>
    bool Enabled { get; }

    /// <summary>True when provider sync may run for <paramref name="tenant"/> now. Always true while billing is Disabled.</summary>
    bool Allows(Guid tenant);
}


/// <summary>The Disabled-mode gate: every tenant may sync, exactly as before billing existed.</summary>
internal sealed class OpenProviderSyncGate : IProviderSyncGate
{
    public bool Enabled => false;

    public bool Allows(Guid tenant) => true;
}


/// <summary>
/// The Enabled-mode gate. It is the same rule as <see cref="IEntitlementService.AllowsProviderSync"/> (an active paid period plus a connectivity
/// entitlement: base plan, package or standalone subscription), evaluated for an explicit tenant against the stored licence.
/// </summary>
internal sealed class EntitlementProviderSyncGate(BillingOptions options, ILicenceStore licences, TimeProvider time) : IProviderSyncGate
{
    public bool Enabled => options.Mode == BillingMode.Enabled;

    public bool Allows(Guid tenant) =>
        new EntitlementService(options, new StoredLicenceProvider(licences, () => tenant), time).AllowsProviderSync();
}


/// <summary>A sync was skipped because the tenant's connectivity subscription is inactive. Nothing was called and no budget was spent; data is untouched.</summary>
internal sealed class SyncPausedException() : Exception(ProviderSyncPause.Reason);
