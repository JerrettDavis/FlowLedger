using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.HostStores;

namespace FlowLedger.Infrastructure.AccountLifecycle;

/// <summary>
/// The irreversible half of account deletion (#316). With tenant encryption on it runs the operator crypto-shred (<see cref="KeyLifecycle"/>:
/// destroy every DEK of the tenant, then erase its rows on its own shard), so ciphertext that survives in a snapshot or an off-site copy can never
/// be opened. With encryption off there are no keys to destroy: it erases the live rows only and reports <c>Shredded=false</c> (backups keep
/// readable copies until retention expires them). Both paths are idempotent, so a purge that failed half way is finished by the next pass.
/// The audit row carries no tenant id (tenant erasure removes a tenant's audit rows; the record of a purge must outlive it).
/// </summary>
internal sealed class AccountPurger(ITenantErasure erasure, KeyLifecycle? lifecycle, IAuditLog? audit, TimeProvider clock) : IAccountPurger
{
    public async Task<AccountPurgeResult> PurgeAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (erasure.RefusalFor(tenantId) is { } refusal)
        {
            throw new TenantErasureRefusedException(refusal);
        }

        AccountPurgeResult result;
        if (lifecycle is not null)
        {
            var report = await lifecycle.CryptoShredAsync(tenantId, KeyLifecycle.ConfirmationTokenFor(tenantId), ct);
            result = new AccountPurgeResult(
                tenantId, report.ColumnEncryptionOn, report.KeyVersionsDestroyed, report.Erasure?.TotalRows ?? 0, report.Erasure?.FilesDeleted ?? 0);
        }
        else
        {
            var erased = await erasure.EraseAsync(tenantId, ct);
            result = new AccountPurgeResult(tenantId, false, 0, erased.TotalRows, erased.FilesDeleted);
        }

        if (audit is not null)
        {
            await audit.AppendAsync(new AuditEvent(
                "tenant.account-purge", "system/account-lifecycle", null,
                $"tenant={tenantId:D} shredded={result.Shredded.ToString().ToLowerInvariant()} keyVersions={result.KeyVersionsDestroyed} rows={result.RowsDeleted} files={result.FilesDeleted}",
                null, null, null, clock.GetUtcNow()), ct);
        }

        return result;
    }
}

/// <summary>
/// Stand-ins registered while <c>AccountLifecycle:SelfDelete:Enabled</c> is false: the Application handlers are registered by convention and need these
/// ports to be constructible, but with the flag off no route, middleware or job ever calls them (nothing is ever locked or due).
/// </summary>
internal sealed class DisabledAccountDeletionStore : IAccountDeletionStore
{
    public Task<AccountDeletionStatus> GetAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(new AccountDeletionStatus(false, null, null));

    public Task<AccountDeletionStatus?> RequestAsync(Guid tenantId, DateTimeOffset requestedUtc, DateTimeOffset purgeAfterUtc, CancellationToken ct = default) =>
        Task.FromResult<AccountDeletionStatus?>(null);

    public Task<bool> CancelAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(false);

    public Task<bool> IsLockedAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(false);

    public Task<IReadOnlySet<Guid>> ListLockedAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    public Task<IReadOnlyList<Guid>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>([]);

    public Task MarkPurgedAsync(Guid tenantId, DateTimeOffset purgedUtc, CancellationToken ct = default) => Task.CompletedTask;
}

/// <inheritdoc cref="DisabledAccountDeletionStore"/>
internal sealed class DisabledAccountPurger : IAccountPurger
{
    public Task<AccountPurgeResult> PurgeAsync(Guid tenantId, CancellationToken ct = default) =>
        throw new InvalidOperationException("Account deletion is not enabled (AccountLifecycle:SelfDelete:Enabled).");
}
