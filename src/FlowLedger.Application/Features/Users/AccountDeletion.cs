using Microsoft.Extensions.Logging;

namespace FlowLedger.Application.Features.Users;

/// <summary>
/// Settings of the user-facing account deletion (#316). Everything is off by default: with <see cref="Enabled"/> false the original
/// immediate <c>delete-my-data</c> behaviour is unchanged and none of the deletion routes, the lock or the purge job exist.
/// Needs <c>TenantProtection:Directory=true</c> (the pending state lives on the directory tenant row); the host refuses to start otherwise.
/// </summary>
internal sealed record AccountLifecycleOptions(bool Enabled, int GraceDays)
{
    public const string EnabledKey = "AccountLifecycle:SelfDelete:Enabled";
    public const string GraceDaysKey = "AccountLifecycle:SelfDelete:GraceDays";
    public const int DefaultGraceDays = 30;
}

/// <summary>Where a tenant is in the deletion lifecycle. <see cref="Pending"/> is the soft-delete grace period.</summary>
internal sealed record AccountDeletionStatus(bool Pending, DateTimeOffset? RequestedUtc, DateTimeOffset? PurgeAfterUtc);

/// <summary>
/// Port: durable soft-delete state of a tenant (the directory tenant row). All ids are ledger tenant ids. A tenant that is pending deletion
/// is "locked": the API refuses everything except the <c>/api/account</c> routes and background jobs skip it, so nothing writes to it
/// between the request and the purge.
/// </summary>
internal interface IAccountDeletionStore
{
    Task<AccountDeletionStatus> GetAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Marks the tenant pending deletion. Idempotent: an already pending tenant keeps its original dates and that status is returned. Null when the tenant is not in the directory.</summary>
    Task<AccountDeletionStatus?> RequestAsync(Guid tenantId, DateTimeOffset requestedUtc, DateTimeOffset purgeAfterUtc, CancellationToken ct = default);

    /// <summary>Returns a pending tenant to active. False when it was not pending (including after the purge).</summary>
    Task<bool> CancelAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>True while the tenant is pending deletion. Cached briefly; <see cref="RequestAsync"/> and <see cref="CancelAsync"/> refresh it in this process.</summary>
    Task<bool> IsLockedAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Every tenant currently pending deletion (for background fan-out to skip).</summary>
    Task<IReadOnlySet<Guid>> ListLockedAsync(CancellationToken ct = default);

    /// <summary>Tenants whose grace period has ended.</summary>
    Task<IReadOnlyList<Guid>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default);

    /// <summary>After a successful purge: removes the tenant's directory logins and billing customer mapping and marks the row deleted.</summary>
    Task MarkPurgedAsync(Guid tenantId, DateTimeOffset purgedUtc, CancellationToken ct = default);
}

/// <summary>
/// Port: cancels the tenant's processor subscriptions (the billing hook). A no-op when billing is not enabled. Throws when the processor
/// refuses, so a deletion never leaves a paying subscription behind unnoticed.
/// </summary>
internal interface ITenantBillingCancellation
{
    /// <returns>How many subscriptions were cancelled.</returns>
    Task<int> CancelAllAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>What the purge did for one tenant. <see cref="Shredded"/> is false when tenant encryption is off, so backups still hold readable rows.</summary>
internal sealed record AccountPurgeResult(Guid TenantId, bool Shredded, int KeyVersionsDestroyed, int RowsDeleted, int FilesDeleted);

/// <summary>Port: irreversibly destroys a tenant's keys (when encryption is on) and erases its rows and files. Idempotent.</summary>
internal interface IAccountPurger
{
    Task<AccountPurgeResult> PurgeAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Result of <see cref="RequestAccountDeletionHandler"/>.</summary>
internal sealed record RequestAccountDeletionOutcome(
    AccountDeletionStatus? Status, IReadOnlyList<ProviderRevocationResult> Providers, int SubscriptionsCancelled, string? Refusal, bool ConfirmationMismatch)
{
    public bool Done => Status is { Pending: true };
}

/// <summary>
/// Step one of account deletion (#316): after the typed confirmation, cancels the billing subscription, revokes bank-provider consent
/// (best effort) and starts the grace period. Nothing is erased yet: the owner can still export (the export route stays open) and can restore
/// the account until <c>PurgeAfterUtc</c>. A billing failure aborts BEFORE any state changes, so the request can simply be retried.
/// </summary>
internal sealed class RequestAccountDeletionHandler(
    IAccountDeletionStore store, ITenantProviderRevocation revocation, ITenantBillingCancellation billing, ITenantErasure erasure,
    AccountLifecycleOptions options, TimeProvider clock)
{
    public async Task<RequestAccountDeletionOutcome> HandleAsync(Guid tenantId, string? confirmation, CancellationToken ct = default)
    {
        if (!string.Equals(confirmation?.Trim(), DeleteMyDataHandler.ConfirmationPhrase, StringComparison.Ordinal))
        {
            return new RequestAccountDeletionOutcome(null, [], 0, $"Type \"{DeleteMyDataHandler.ConfirmationPhrase}\" to confirm.", ConfirmationMismatch: true);
        }

        // Same refusal rule as erasure (empty id, the household tenant), before any side effect.
        if (erasure.RefusalFor(tenantId) is { } refusal)
        {
            return new RequestAccountDeletionOutcome(null, [], 0, refusal, ConfirmationMismatch: false);
        }

        var existing = await store.GetAsync(tenantId, ct);
        if (existing.Pending)
        {
            return new RequestAccountDeletionOutcome(existing, [], 0, null, ConfirmationMismatch: false);
        }

        var cancelled = await billing.CancelAllAsync(tenantId, ct);
        var providers = await revocation.RevokeAllAsync(tenantId, ct);
        var now = clock.GetUtcNow();
        var status = await store.RequestAsync(tenantId, now, now.AddDays(options.GraceDays), ct);
        return status is null
            ? new RequestAccountDeletionOutcome(null, providers, cancelled, "This account is not registered in the tenant directory, so it cannot be scheduled for deletion.", ConfirmationMismatch: false)
            : new RequestAccountDeletionOutcome(status, providers, cancelled, null, ConfirmationMismatch: false);
    }
}

/// <summary>Restores an account that is still inside its grace period. Billing and bank links are NOT restored: the person re-subscribes and re-links.</summary>
internal sealed class CancelAccountDeletionHandler(IAccountDeletionStore store)
{
    public Task<bool> HandleAsync(Guid tenantId, CancellationToken ct = default) => store.CancelAsync(tenantId, ct);
}

/// <summary>Reads the deletion state of the caller's own tenant.</summary>
internal sealed class GetAccountDeletionStatusHandler(IAccountDeletionStore store)
{
    public Task<AccountDeletionStatus> HandleAsync(Guid tenantId, CancellationToken ct = default) => store.GetAsync(tenantId, ct);
}

/// <summary>What one purge pass did. <see cref="Failed"/> tenants stay pending and are retried by the next pass.</summary>
internal sealed record AccountPurgePassResult(IReadOnlyList<AccountPurgeResult> Purged, IReadOnlyList<Guid> Failed);

/// <summary>Step two (#316): purges every tenant whose grace period has ended. One tenant failing never blocks the others; a tenant is marked purged only after its purge succeeded.</summary>
internal sealed partial class PurgeDueAccountsHandler(IAccountDeletionStore store, IAccountPurger purger, TimeProvider clock, ILogger<PurgeDueAccountsHandler> logger)
{
    public async Task<AccountPurgePassResult> HandleAsync(CancellationToken ct = default)
    {
        var purged = new List<AccountPurgeResult>();
        var failed = new List<Guid>();
        foreach (var tenant in await store.ListDueAsync(clock.GetUtcNow(), ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                purged.Add(await purger.PurgeAsync(tenant, ct));
                await store.MarkPurgedAsync(tenant, clock.GetUtcNow(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(tenant);
                LogPurgeFailed(logger, ex, tenant);
            }
        }

        return new AccountPurgePassResult(purged, failed);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Account purge failed for tenant {TenantId}; it stays pending and the next pass retries it.")]
    private static partial void LogPurgeFailed(ILogger logger, Exception exception, Guid tenantId);
}
