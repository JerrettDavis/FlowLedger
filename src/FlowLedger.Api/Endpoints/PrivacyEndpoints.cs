using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.DataSafety;
using FlowLedger.Application.Features.Users;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// Owner self-service privacy actions (#189). Unlike <c>/api/data/*</c> these are NOT household-admin routes: they act on the caller's own
/// tenant only (the id comes from the verified tenant context, never from the request).
/// </summary>
internal static class PrivacyEndpoints
{
    internal sealed record DeleteMyDataRequest(string? Confirmation);

    internal static IEndpointRouteBuilder MapPrivacyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/account").WithTags("Privacy").RequireRateLimiting("write");

        group.MapPost("/delete-my-data", async (DeleteMyDataRequest? body, ITenantContext tenant, IServiceProvider services, DeleteMyDataHandler handler, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (services.GetService<AccountLifecycleOptions>() is { Enabled: true })
            {
                // #316: with self-service deletion on there is ONE delete path, and it is the soft-delete (grace period, final export, purge).
                // The immediate hard erase below stays only for installs that have not switched it on.
                return await RequestDeletionAsync(body?.Confirmation, tenant.TenantId, services.GetRequiredService<RequestAccountDeletionHandler>(), loggers, ct);
            }

            var outcome = await handler.HandleAsync(tenant.TenantId, body?.Confirmation, ct);
            var audit = loggers.CreateLogger("TenantSelfErasure");
            if (outcome.ConfirmationMismatch)
            {
                return Results.Problem(title: outcome.Refusal, statusCode: StatusCodes.Status400BadRequest);
            }

            if (!outcome.Done)
            {
                ApiLog.TenantSelfErasureRefused(audit, tenant.TenantId);
                return Results.Problem(title: "Deletion refused", detail: outcome.Refusal, statusCode: StatusCodes.Status409Conflict);
            }

            var erasure = outcome.Erasure!;
            // Audit line: ids and counts only (Guids and integers cannot carry log-forging text).
            ApiLog.TenantSelfErased(audit, tenant.TenantId, erasure.TotalRows, erasure.RowsDeleted.Count, erasure.FilesDeleted);
            return Results.Ok(new
            {
                tenantId = tenant.TenantId,
                rowsDeleted = erasure.RowsDeleted,
                totalRows = erasure.TotalRows,
                filesDeleted = erasure.FilesDeleted,
                erasedUtc = erasure.ErasedUtc,
                providers = outcome.Providers.Select(p => new { connector = p.Connector, status = p.Status.ToString().ToLowerInvariant() }),
            });
        })
        .WithName("DeleteMyData")
        .WithSummary("Permanently erase every row and stored file of the caller's own tenant after typed confirmation; asks bank connectors to revoke first (best effort); audited");

        // #316: self-service export. NOT behind RequireFeatureOf (a lapsed licence must never lock a person out of their own data) and takes no
        // scope or tenant parameter, so the query string cannot name another tenant. The zip is deleted from the server as soon as it is sent.
        group.MapGet("/export", async (ExportMyAccountDataHandler handler, CancellationToken ct) =>
        {
            string zip;
            try
            {
                zip = await handler.HandleAsync(ct);
            }
            catch (NotSupportedException ex)
            {
                // Only reachable if the archive cannot resolve the tenant shard; sharded installs export per tenant (#337).
                return Results.Problem(title: "Export is not available on this installation", detail: ex.Message, statusCode: StatusCodes.Status501NotImplemented);
            }

            var stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, ApiLimits.FileStreamBufferBytes, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", $"flowledger-my-data-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
        })
        .WithName("ExportMyData")
        .WithSummary("Download the caller's own tenant data as a portable zip (CSV per table + manifest with hashes); always available, even when the licence has lapsed; audited");

        // #316: soft-delete lifecycle. The routes are always in the route table (so the audit name check holds) but answer 404 unless
        // AccountLifecycle:SelfDelete:Enabled is true.
        {
            group.MapGet("/deletion", async (ITenantContext tenant, AccountLifecycleOptions lifecycle, GetAccountDeletionStatusHandler handler, CancellationToken ct) =>
                !lifecycle.Enabled ? Results.NotFound() : Results.Ok(DeletionBody(await handler.HandleAsync(tenant.TenantId, ct))))
                .WithName("GetAccountDeletion")
                .WithSummary("Whether the caller's account is scheduled for deletion, and when it will be purged");

            group.MapPost("/deletion/cancel", async (ITenantContext tenant, AccountLifecycleOptions lifecycle, CancelAccountDeletionHandler handler, CancellationToken ct) =>
                !lifecycle.Enabled ? Results.NotFound()
                : await handler.HandleAsync(tenant.TenantId, ct)
                    ? Results.Ok(new { restored = true, note = "Billing and bank links were cancelled when deletion was requested: subscribe and link your banks again." })
                    : Results.Problem(title: "Nothing to restore", detail: "This account is not scheduled for deletion.", statusCode: StatusCodes.Status409Conflict))
                .WithName("CancelAccountDeletion")
                .WithSummary("Restore an account that is still inside its deletion grace period; audited");
        }

        return app;
    }

    private static object DeletionBody(AccountDeletionStatus status) => new
    {
        pending = status.Pending,
        requestedUtc = status.RequestedUtc,
        purgeAfterUtc = status.PurgeAfterUtc,
        exportUrl = "/api/account/export",
    };

    private static async Task<IResult> RequestDeletionAsync(string? confirmation, Guid tenantId, RequestAccountDeletionHandler handler, ILoggerFactory loggers, CancellationToken ct)
    {
        var audit = loggers.CreateLogger("TenantSelfDeletion");
        RequestAccountDeletionOutcome outcome;
        try
        {
            outcome = await handler.HandleAsync(tenantId, confirmation, ct);
        }
        catch (BillingProviderException)
        {
            // Nothing was changed (billing is cancelled first): the request can simply be repeated.
            return Results.Problem(title: "Could not cancel the subscription", detail: "The payment processor did not confirm the cancellation, so the account was not scheduled for deletion. Try again shortly.", statusCode: StatusCodes.Status502BadGateway);
        }

        if (outcome.ConfirmationMismatch)
        {
            return Results.Problem(title: outcome.Refusal, statusCode: StatusCodes.Status400BadRequest);
        }

        if (!outcome.Done)
        {
            ApiLog.TenantSelfErasureRefused(audit, tenantId);
            return Results.Problem(title: "Deletion refused", detail: outcome.Refusal, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new
        {
            tenantId,
            scheduled = true,
            requestedUtc = outcome.Status!.RequestedUtc,
            purgeAfterUtc = outcome.Status.PurgeAfterUtc,
            exportUrl = "/api/account/export",
            subscriptionsCancelled = outcome.SubscriptionsCancelled,
            providers = outcome.Providers.Select(p => new { connector = p.Connector, status = p.Status.ToString().ToLowerInvariant() }),
            totalRows = 0,
            filesDeleted = 0,
        });
    }
}
