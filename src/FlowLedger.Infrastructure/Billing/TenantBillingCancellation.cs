using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.TenantDirectory;

namespace FlowLedger.Infrastructure.Billing;

/// <summary>
/// The billing hook of account deletion (#316): cancels every subscription the processor is still billing for the tenant, immediately. The
/// customer mapping is left in place until the purge so the resulting <c>customer.subscription.deleted</c> webhook still resolves to the tenant.
/// Registered only when <c>Billing:Mode=Enabled</c>; otherwise <see cref="NoBillingCancellation"/> stands in.
/// </summary>
internal sealed class TenantBillingCancellation(DirectoryBillingStore store, ISubscriptionCanceller canceller) : ITenantBillingCancellation
{
    public async Task<int> CancelAllAsync(Guid tenantId, CancellationToken ct = default)
    {
        var ids = await store.BillingSubscriptionIdsAsync(tenantId, ct);
        foreach (var id in ids)
        {
            await canceller.CancelSubscriptionAsync(id, ct);
        }

        return ids.Count;
    }
}

/// <summary>Billing is not enabled on this installation: there is nothing to cancel.</summary>
internal sealed class NoBillingCancellation : ITenantBillingCancellation
{
    public Task<int> CancelAllAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(0);
}
