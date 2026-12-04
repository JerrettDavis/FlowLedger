using System.Collections.Concurrent;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.AccountLifecycle;

/// <summary>
/// <see cref="IAccountDeletionStore"/> over the directory tenant row (#316): <c>status</c>, <c>deletion_requested_utc</c> and
/// <c>purge_after_utc</c>. Ledger ids map to a directory <c>tenant_ref</c> through <see cref="DirectoryTenantRefResolver"/>; a tenant that is not
/// in the directory is never locked. The per-request lock check is cached for <see cref="LockTtl"/> (and refreshed immediately in this
/// process by a request or restore), so other processes notice a change within that window.
/// </summary>
internal sealed class DirectoryAccountDeletionStore(
    DirectoryDb directory, DirectoryTenantRefResolver refs, ILedgerTenantIdDeriver deriver, TimeProvider clock) : IAccountDeletionStore
{
    public static readonly TimeSpan LockTtl = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Guid, (bool Locked, DateTimeOffset Expires)> _locks = new();

    public async Task<AccountDeletionStatus> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await refs.ResolveAsync(tenantId, ct) is not { } tenantRef)
        {
            return new AccountDeletionStatus(false, null, null);
        }

        await using var db = directory.Create();
        var row = await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.TenantRef == tenantRef, ct);
        return ToStatus(row);
    }

    public async Task<AccountDeletionStatus?> RequestAsync(Guid tenantId, DateTimeOffset requestedUtc, DateTimeOffset purgeAfterUtc, CancellationToken ct = default)
    {
        if (await refs.ResolveAsync(tenantId, ct) is not { } tenantRef)
        {
            return null;
        }

        await using var db = directory.Create();
        var row = await db.Set<DirectoryTenantRecord>().FirstOrDefaultAsync(t => t.TenantRef == tenantRef, ct);
        if (row is null || row.Status == DirectoryTenantRecord.StatusDeleted)
        {
            return null;
        }

        if (row.Status != DirectoryTenantRecord.StatusPendingDeletion)
        {
            row.Status = DirectoryTenantRecord.StatusPendingDeletion;
            row.DeletionRequestedUtc = requestedUtc;
            row.PurgeAfterUtc = purgeAfterUtc;
            await db.SaveChangesAsync(ct);
        }

        _locks[tenantId] = (true, clock.GetUtcNow() + LockTtl);
        return ToStatus(row);
    }

    public async Task<bool> CancelAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await refs.ResolveAsync(tenantId, ct) is not { } tenantRef)
        {
            return false;
        }

        await using var db = directory.Create();
        var changed = await db.Set<DirectoryTenantRecord>()
            .Where(t => t.TenantRef == tenantRef && t.Status == DirectoryTenantRecord.StatusPendingDeletion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, DirectoryTenantRecord.StatusActive)
                .SetProperty(t => t.DeletionRequestedUtc, (DateTimeOffset?)null)
                .SetProperty(t => t.PurgeAfterUtc, (DateTimeOffset?)null), ct);
        _locks[tenantId] = (false, clock.GetUtcNow() + LockTtl);
        return changed > 0;
    }

    public async Task<bool> IsLockedAsync(Guid tenantId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        if (_locks.TryGetValue(tenantId, out var cached) && cached.Expires > now)
        {
            return cached.Locked;
        }

        var locked = (await GetAsync(tenantId, ct)).Pending;
        _locks[tenantId] = (locked, now + LockTtl);
        return locked;
    }

    public async Task<IReadOnlySet<Guid>> ListLockedAsync(CancellationToken ct = default)
    {
        await using var db = directory.Create();
        var rows = await db.Set<DirectoryTenantRecord>().AsNoTracking().Where(t => t.Status == DirectoryTenantRecord.StatusPendingDeletion).ToListAsync(ct);
        return rows.Select(LedgerId).ToHashSet();
    }

    public async Task<IReadOnlyList<Guid>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        await using var db = directory.Create();
        var rows = await db.Set<DirectoryTenantRecord>().AsNoTracking()
            .Where(t => t.Status == DirectoryTenantRecord.StatusPendingDeletion && t.PurgeAfterUtc != null && t.PurgeAfterUtc <= nowUtc)
            .ToListAsync(ct);
        return [.. rows.Select(LedgerId)];
    }

    public async Task MarkPurgedAsync(Guid tenantId, DateTimeOffset purgedUtc, CancellationToken ct = default)
    {
        if (await refs.ResolveAsync(tenantId, ct) is not { } tenantRef)
        {
            return;
        }

        await using var db = directory.Create();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Identity and billing mapping go; the tenant row stays as the tombstone (its legacy id is never reused) and so do the billing event
            // and licence history rows an operator may need for accounting (they carry no ledger data).
            await db.Logins.Where(l => l.TenantRef == tenantRef).ExecuteDeleteAsync(ct);
            await db.BillingCustomers.Where(c => c.TenantRef == tenantRef).ExecuteDeleteAsync(ct);
            await db.Set<DirectoryTenantRecord>().Where(t => t.TenantRef == tenantRef).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, DirectoryTenantRecord.StatusDeleted)
                .SetProperty(t => t.PurgeAfterUtc, (DateTimeOffset?)null), ct);
            await tx.CommitAsync(ct);
        });
        _locks.TryRemove(tenantId, out _);
    }

    private Guid LedgerId(DirectoryTenantRecord row) => row.LegacyTenantId ?? deriver.Derive(row.TenantRef);

    private static AccountDeletionStatus ToStatus(DirectoryTenantRecord? row) =>
        row is { Status: DirectoryTenantRecord.StatusPendingDeletion }
            ? new AccountDeletionStatus(true, row.DeletionRequestedUtc, row.PurgeAfterUtc)
            : new AccountDeletionStatus(false, null, null);
}
