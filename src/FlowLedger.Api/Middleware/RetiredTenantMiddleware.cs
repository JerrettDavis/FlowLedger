using FlowLedger.Api.Tenancy;
using FlowLedger.Infrastructure.TenantDirectory;

namespace FlowLedger.Api.Middleware;

/// <summary>
/// Fails closed for a request that still carries a ledger tenant id the tenant no longer uses (issue #315): after the ledger id re-key (or its rollback) a
/// stale session or signed header naming the old id would read an empty tenant or write orphan rows under it. The request gets the same 401 as a missing
/// tenant header, so the web app signs the user in again and picks up the current id. A no-op unless the tenant directory is on, and while no tenant has been
/// re-keyed the blocked set is empty.
/// </summary>
internal sealed class RetiredTenantMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (context.RequestServices.GetService<LedgerIdentityCache>() is { } identities
            && context.Request.Headers.TryGetValue("X-Tenant-Id", out var header)
            && Guid.TryParse(header, out var tenant)
            && identities.IsBlocked(tenant))
        {
            throw new TenantResolutionException();
        }

        return next(context);
    }
}
