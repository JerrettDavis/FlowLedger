namespace FlowLedger.Application.Features.Billing;

/// <summary>What applying a verified webhook did.</summary>
internal enum BillingApplyOutcome
{
    /// <summary>The event changed stored state.</summary>
    Applied = 0,

    /// <summary>The event id was seen before (a redelivery or replay); nothing changed.</summary>
    Duplicate,

    /// <summary>The processor customer is not in the customer mapping (another product on the account, or not ours); nothing changed.</summary>
    UnknownCustomer,

    /// <summary>An event type FlowLedger does not act on, or one with nothing to store.</summary>
    Ignored,
}

/// <summary>
/// Durable billing state in the directory store (ADR 0024, never the ledger). The tenant argument is the ledger tenant id the request runs
/// as; mapping it to the directory tenant reference is the store's business.
/// </summary>
internal interface IBillingStore
{
    Task<string?> FindCustomerAsync(Guid tenant, CancellationToken ct);

    /// <summary>
    /// A stable opaque key for creating this tenant processor customer idempotently. Derived from the directory tenant reference, never from the
    /// ledger tenant id, so nothing that joins a ledger row to a person is ever sent to the processor.
    /// </summary>
    /// <exception cref="BillingTenantUnknownException">The tenant is not in the directory.</exception>
    Task<string> CustomerIdempotencyKeyAsync(Guid tenant, CancellationToken ct);

    /// <summary>Maps <paramref name="customerId"/> to the tenant; when the tenant is already mapped the existing customer wins and is returned.</summary>
    /// <exception cref="BillingTenantUnknownException">The tenant is not in the directory.</exception>
    Task<string> SaveCustomerAsync(Guid tenant, string customerId, CancellationToken ct);

    /// <summary>True when the tenant already has a subscription the processor is billing (a second Checkout would double-bill).</summary>
    Task<bool> HasActiveSubscriptionAsync(Guid tenant, CancellationToken ct);

    /// <summary>
    /// Applies one verified event atomically and idempotently by event id. The tenant is resolved only from <c>CustomerId</c> through
    /// the customer mapping.
    /// </summary>
    Task<BillingApplyOutcome> ApplyAsync(BillingWebhookEvent evt, CancellationToken ct);
}

/// <summary>Reads a tenant paid history (periods, add-ons, connectivity) for the entitlement evaluator. Synchronous because the gate is.</summary>
internal interface ILicenceStore
{
    LicenceRecord? Load(Guid tenant);
}

/// <summary>
/// The durable <see cref="ILicenceProvider"/>: the current tenant stored paid periods and add-ons feed the same evaluator the B1
/// fallback-version rule uses. A tenant with no purchases (or no current tenant) has no licence, so only free features pass.
/// </summary>
internal sealed class StoredLicenceProvider(ILicenceStore store, Func<Guid?> currentTenant) : ILicenceProvider
{
    public LicenceRecord? Current() => currentTenant() is { } tenant ? store.Load(tenant) : null;
}
