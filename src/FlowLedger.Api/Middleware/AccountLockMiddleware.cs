using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Features.Users;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Middleware;

/// <summary>
/// The write fence of account deletion (#316). While a tenant is pending deletion (the soft-delete grace period) every <c>/api</c> request for it
/// is refused with 423 except the <c>/api/account</c> routes (status, restore, the final export, and the deletion request itself), so nothing
/// writes to the tenant between the request and the purge (a write after the crypto-shred would mint a fresh key for an empty tenant).
/// Only added to the pipeline when <c>AccountLifecycle:SelfDelete:Enabled</c> is true. Anonymous endpoints (health, signed webhooks) are not
/// tenant calls and pass through; a request with no resolvable tenant is left for the normal 401 handling.
/// </summary>
internal sealed class AccountLockMiddleware(RequestDelegate next)
{
    private const string AllowedPrefix = "/api/account";

    public async Task InvokeAsync(HttpContext context, IAccountDeletionStore store)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments(AllowedPrefix, StringComparison.OrdinalIgnoreCase) || IsAnonymous(context))
        {
            await next(context);
            return;
        }

        Guid tenant;
        try
        {
            tenant = (context.RequestServices.GetService<ITenantContext>() ?? throw new TenantResolutionException()).TenantId;
        }
        catch (TenantResolutionException)
        {
            await next(context);
            return;
        }

        if (await store.IsLockedAsync(tenant, context.RequestAborted))
        {
            await Results.Problem(
                title: "Account scheduled for deletion",
                detail: "This account is scheduled for deletion and is read-only until it is restored or purged. Export your data or restore the account under /api/account.",
                statusCode: StatusCodes.Status423Locked).ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    private static bool IsAnonymous(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null;
}
