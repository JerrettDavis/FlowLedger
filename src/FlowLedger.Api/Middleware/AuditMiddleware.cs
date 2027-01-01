using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Middleware;

/// <summary>
/// Writes an <c>audit_events</c> row for every request that reaches one of the sensitive endpoints below (connector link/unlink,
/// data export/import/backup-now, integration and Home Assistant credential changes, login linking, key rotation, tenant offboarding and
/// destructive edits such as deactivating an account, merging duplicates or deleting a saved report, sheet row or rule). Keyed by endpoint name so a
/// route change cannot silently drop auditing; <c>AuditMiddlewareTests</c> pins that every name still exists.
/// A failing audit write is logged and never changes the response (the action already happened).
/// </summary>
internal sealed class AuditMiddleware(RequestDelegate next, ILogger<AuditMiddleware> logger)
{
    /// <summary>Endpoint name to audit action.</summary>
    internal static readonly IReadOnlyDictionary<string, string> AuditedEndpoints = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SetAccountConnector"] = "connector.link",
        ["ClearAccountConnector"] = "connector.unlink",
        ["Connect"] = "connector.connect",
        ["MxConnectToken"] = "connector.mx_connect",
        ["QuilttSession"] = "connector.quiltt_session",
        ["BackupNow"] = "data.backup_now",
        ["ExportData"] = "data.export",
        ["ImportData"] = "data.import",
        ["SaveHomeAssistantSettings"] = "home_assistant.save",
        ["CreateIntegration"] = "integration.create",
        ["UpdateIntegration"] = "integration.update",
        ["DeleteIntegration"] = "integration.delete",
        ["RotateIntegrationSecret"] = "integration.rotate_secret",
        ["RequestPluginHost"] = "integration_host.request",
        ["DecidePluginHost"] = "integration_host.decide",
        ["CreateLinkCode"] = "user.link_code",
        ["RedeemLinkCode"] = "user.link",
        ["UnlinkLogin"] = "user.unlink",

        // Tenant roles (#353). The new role is part of the route (role change) or the query (link code), so the trail records what was granted.
        ["ChangeLoginRole"] = "user.role_change",
        ["TransferOwnership"] = "user.ownership_transfer",

        // Key rotation and destructive edits (#193).
        ["ReencryptSecrets"] = "secrets.reencrypt",
        ["SealRawArchive"] = "archive.seal",
        ["OffboardTenant"] = "tenant.offboard",
        ["DeleteMyData"] = "tenant.self_delete",
        ["ExportMyData"] = "tenant.self_export",
        ["CancelAccountDeletion"] = "tenant.self_delete_cancel",
        ["DeactivateAccount"] = "account.deactivate",
        ["DeactivateAsset"] = "asset.deactivate",
        ["DeactivateRecurringFlow"] = "recurring.deactivate",
        ["DeleteCategory"] = "category.delete",
        ["MergeDuplicate"] = "transaction.merge_duplicate",
        ["ClearAutoCategories"] = "category.clear_auto",
        ["DeleteBudget"] = "budget.delete",
        ["DeleteGoal"] = "goal.delete",
        ["DeleteReport"] = "report.delete",
        ["DeleteSheetBill"] = "sheet.row_delete",
        ["DeleteCategoryRule"] = "category_rule.delete",
        ["DeleteMerchantAlias"] = "merchant_alias.delete",

        // Operator setup wizard (#297). Targets are routes, never values: nothing a request body carries is recorded.
        ["SaveSetupStep"] = "setup.save",
        ["VerifySetupStep"] = "setup.verify",
        ["LiveCheckSetupStep"] = "setup.live_check",
        ["ConfirmSetupLive"] = "setup.confirm_live",
        ["GenerateSetupKey"] = "setup.generate_key",
        ["ConfirmSetupKeyBackup"] = "setup.confirm_key_backup",
        ["SetSetupMode"] = "setup.set_mode",
        ["ProvisionSetupStripe"] = "setup.provision_stripe",
        ["SendSetupTestEmail"] = "setup.test_email",
        ["CheckSetupEmailDns"] = "setup.check_email_dns",

        // Pre-flight rehearsals (#338). Route only: the pasted escrow keys and the typed confirmation are never recorded.
        ["ProveSetupEscrow"] = "setup.rehearsal_escrow",
        ["DetectSetupDuplicateTenant"] = "setup.rehearsal_duplicates_detect",
        ["SnapshotSetupDuplicateTenant"] = "setup.rehearsal_duplicates_snapshot",
        ["RemoveSetupDuplicateTenant"] = "setup.rehearsal_duplicates_remove",
    };

    /// <summary>Audit action of the tenant-less operator record written next to <c>tenant.self_export</c> (#316/#337).</summary>
    internal const string OperatorExportAction = "operator.account-export";

    /// <summary>
    /// Stable, non-reversible reference to a tenant for records that must outlive it: SHA-256 of a fixed label plus the tenant id, as lowercase hex.
    /// An operator who knows a tenant id can recompute it to find that tenant's export history; the row itself never carries the id.
    /// </summary>
    internal static string TenantRef(Guid tenantId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"flowledger.tenant-ref:{tenantId:D}")));

    public async Task InvokeAsync(HttpContext context, IAuditLog audit, TimeProvider clock)
    {
        var endpoint = context.GetEndpoint();
        var name = endpoint?.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
        if (name is null || !AuditedEndpoints.TryGetValue(name, out var action))
        {
            await next(context);
            return;
        }

        // The exception handler sits outside this middleware, so on a throw the response status is still 200 here: record 500.
        int? thrown = null;
        try
        {
            await next(context);
        }
        catch (Exception)
        {
            thrown = StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            await TryRecordAsync(context, audit, clock, action, thrown);
        }
    }

    private async Task TryRecordAsync(HttpContext context, IAuditLog audit, TimeProvider clock, string action, int? statusOverride)
    {
        try
        {
            Guid? tenantId = null;
            var userId = Guid.Empty;
            try
            {
                var tenant = context.RequestServices.GetService<ITenantContext>();
                if (tenant is not null)
                {
                    tenantId = tenant.TenantId;
                    userId = tenant.UserId;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Tenant could not be resolved (fails closed elsewhere); audit the attempt without one.
            }

            // #353: with roles on, name the login that acted (the tenant context alone cannot tell the household's logins apart).
            var login = tenantId is { } tid ? context.RequestServices.GetService<FlowLedger.Api.Tenancy.IActingLogin>()?.LoginFor(tid) : null;
            var principal = context.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } n } ? n : "anonymous";
            var actor = userId == Guid.Empty ? principal : $"{principal}/{userId}";
            if (login is { } actingLogin && context.RequestServices.GetService<FlowLedger.Application.Features.Users.TenantRolesOptions>() is { Enabled: true })
            {
                actor += $"/login={actingLogin:N}";
            }
            // Decoded path: strip control characters so a crafted %0d%0a cannot forge a line in anything that later prints the row.
            var target = context.Request.Path.Value is { } rawPath ? string.Concat(rawPath.Where(c => !char.IsControl(c))) : null;

            // Rules and aliases are identified by their pattern, not an id, so the trail names the one that was deleted (control characters stripped, capped).
            if (target is not null && context.Request.Query.TryGetValue("pattern", out var pattern) && pattern.ToString() is { Length: > 0 } p)
            {
                var clean = string.Concat(p.Where(c => !char.IsControl(c)));
                target += "?pattern=" + (clean.Length > 120 ? clean[..120] : clean);
            }

            // The role a link code grants (validated to a known role name, so nothing a caller typed reaches the log).
            if (target is not null && context.Request.Query.TryGetValue("role", out var roleValue)
                && FlowLedger.Application.Features.Users.TenantRoles.TryParse(roleValue.ToString(), out var grantedRole))
            {
                target += "?role=" + FlowLedger.Application.Features.Users.TenantRoles.ToWire(grantedRole);
            }

            await audit.AppendAsync(new AuditEvent(
                action,
                actor,
                tenantId,
                target,
                context.Connection.RemoteIpAddress?.ToString(),
                Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier,
                statusOverride ?? context.Response.StatusCode,
                clock.GetUtcNow()), CancellationToken.None);
        }
        catch (Exception ex)
        {
            ApiLog.AuditNotRecorded(logger, ex, action);
        }

        if (action == "tenant.self_export")
        {
            await TryRecordOperatorExportAsync(context, audit, clock, statusOverride);
        }
    }

    /// <summary>
    /// Owner decision on #316/#337: the evidence that an export happened must survive a purge. <c>tenant.self_export</c> carries the tenant id, so
    /// tenant erasure and the crypto-shred delete it with the rest of the tenant. This second row has NO tenant id (erasure deletes audit rows by that
    /// column, so it stays), only a one-way tenant reference, the time, the scope and the outcome. It never holds file names, row counts or content.
    /// </summary>
    private async Task TryRecordOperatorExportAsync(HttpContext context, IAuditLog audit, TimeProvider clock, int? statusOverride)
    {
        try
        {
            var tenant = context.RequestServices.GetService<ITenantContext>();
            if (tenant is null)
            {
                return;
            }

            var status = statusOverride ?? context.Response.StatusCode;
            await audit.AppendAsync(new AuditEvent(
                OperatorExportAction,
                "system/account-export",
                null,
                $"tenantRef={TenantRef(tenant.TenantId)} scope=own-tenant status={status}",
                null,
                Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier,
                status,
                clock.GetUtcNow()), CancellationToken.None);
        }
        catch (Exception ex)
        {
            ApiLog.AuditNotRecorded(logger, ex, OperatorExportAction);
        }
    }
}
