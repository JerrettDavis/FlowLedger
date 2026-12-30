using System.Globalization;
using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Endpoints;

internal sealed class SimpleFinInput
{
    public string Credential { get; init; } = string.Empty;
}

internal static class SyncEndpoints
{
    private const string SimpleFinBridgeUrl = "https://bridge.simplefin.org/simplefin/";

    internal static IEndpointRouteBuilder MapSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Sync");

        group.MapPost("/integrations/simplefin/preview", async (SimpleFinInput body, IBridgeSharing sharing,
            IActingLogin actor, ITenantContext tenant, CancellationToken ct) =>
            await sharing.PreviewAsync(actor.LoginFor(tenant.TenantId), body.Credential, ct) is { } preview
                ? Results.Ok(preview) : Results.BadRequest()).WithName("PreviewSimpleFin").RequireRateLimiting("write");

        group.MapPost("/integrations/simplefin/select", async (BridgeSelection body, IBridgeSharing sharing,
            IActingLogin actor, ITenantContext tenant, CancellationToken ct) =>
            await sharing.ApplyAsync(actor.LoginFor(tenant.TenantId), body, null, null, ct) == LinkOutcome.Linked
                ? Results.NoContent() : Results.BadRequest()).WithName("SelectSimpleFin").RequireRateLimiting("write");

        group.MapPost("/integrations/simplefin", async (SimpleFinInput body, FlowLedger.Infrastructure.SimpleFin.SimpleFinBridgeStore bridges,
            FlowLedger.Api.Tenancy.IActingLogin actor, ITenantContext tenant, CancellationToken ct) =>
        {
            var login = actor.LoginFor(tenant.TenantId);
            return await bridges.ConnectAsync(login, body.Credential, ct)
                ? Results.NoContent()
                : Results.Problem(title: "Could not connect SimpleFIN. Check your login and use a fresh setup token or a Bridge access URL.",
                    statusCode: StatusCodes.Status400BadRequest);
        })
        .WithName("ConnectSimpleFin")
        .RequireRateLimiting("write");

        group.MapPost("/connect", async (IFinancialSyncService syncService, DataEnvironmentState env, CancellationToken ct) =>
        {
            if (env.Current == DataEnvironment.Production)
            {
                return Results.Problem(
                    title: "Not available in production",
                    detail: "The demo connect flow is disabled for production data. Use the provider's connect widget (/api/mx/connect-token).",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var memberId = await syncService.ConnectAsync(ct);
            return Results.Ok(new { memberId, provider = ConnectorIds.Simulated });
        })
        .WithName("Connect")
        .WithSummary("Begin a provider connection (simulated by default) for the current tenant")
        .RequireRateLimiting("write");

        // Which provider is active and, for providers with no embeddable widget, where the user links institutions.
        group.MapGet("/integrations/provider", (FlowLedger.Integrations.Abstractions.IFinancialDataProvider provider) =>
            {
                var name = provider.ProviderName;
                var simplefin = name.Contains("simplefin", StringComparison.OrdinalIgnoreCase);
                return Results.Ok(new
                {
                    provider = name,
                    usesWidget = !simplefin,
                    manageUrl = simplefin ? SimpleFinBridgeUrl : null,
                });
            })
            .WithName("GetProviderInfo")
            .WithSummary("Active data provider and where institutions are linked");

        // Every connector this user can link a bank with (never the simulated one), primary first. With several configured the UI
        // lets the user pick; operator-held connectors (SimpleFIN, MX) are offered to the household tenant only.
        group.MapGet("/integrations/link-options", (IConnectorRegistry registry, ITenantContext tenant, IConfiguration cfg) =>
            {
                var household = TenancySettings.Legacy(cfg).LegacyTenantId;
                var options = MultiConnectorSyncService.UsableFor(registry, tenant.TenantId, household)
                    .Where(c => c.Id.Value != ConnectorIds.Simulated)
                    .Select(c => new
                    {
                        id = c.Id.Value,
                        name = c.DisplayName,
                        flow = c.Id.Value == ConnectorIds.Quiltt ? "embedded" : c.Id.Value == ConnectorIds.SimpleFin
                            ? (c.SharedCredentials ? "bridge" : "personal-bridge") : "widget",
                        url = c.Id.Value == ConnectorIds.SimpleFin ? SimpleFinBridgeUrl : null,
                    });
                return Results.Ok(options);
            })
            .WithName("GetLinkOptions")
            .WithSummary("Connectors the current user can link a bank with");

        // Lets the browser decide whether an auto-sync is due without calling the provider.
        group.MapGet("/sync/status", async (
                IConnectorRegistry connectors,
                IConnectorStatusReader status,
                FlowLedger.Infrastructure.SimpleFin.SimpleFinBridgeStore bridges,
                IAccountConnectorLinkStore links,
                FlowLedger.Integrations.Abstractions.IFinancialDataProvider primary,
                IConfiguration cfg,
                IProviderSyncGate gate,
                ITenantContext tenant,
                CancellationToken ct) =>
            {
                // Last successful sync across every enabled connector (each syncs on the same schedule).
                DateTimeOffset? last = null;
                foreach (var c in connectors.Enabled)
                {
                    var t = await status.LastSyncedAtAsync(c.Id, ct);
                    if (t is { } v && (last is null || v > last))
                    {
                        last = v;
                    }
                }

                // A saved Bridge can be ready before its first successful fetch. Other providers
                // and existing household links must remain able to sync independently.
                var needsBankSetup = last is null &&
                    connectors.Enabled.Any(c => c.Id.Value == ConnectorIds.SimpleFin && !c.SharedCredentials) &&
                    !connectors.Enabled.Any(c => c.SharedCredentials && tenant.TenantId == TenancySettings.Legacy(cfg).LegacyTenantId) &&
                    (await bridges.ReadAsync(ct)).Count == 0 && !(await links.ListAsync(ct)).Any();
                var anyReal = connectors.Enabled.Any(c => !c.Traits.HasFlag(ConnectorTraits.SeedsDemoData));
                var minutes = int.TryParse(cfg["Sync:MinIntervalMinutes"], CultureInfo.InvariantCulture, out var m) ? m : (anyReal ? 30 : 0);
                // ADR 0024 B3: a lapsed connectivity subscription pauses provider sync; the page shows it as a status, not an error.
                var paused = SyncPauseStatus.IsPaused(gate, connectors, cfg, tenant.TenantId);
                return Results.Ok(new
                {
                    lastSyncedAt = last,
                    needsBankSetup,
                    minIntervalMinutes = minutes,
                    provider = primary.ProviderName,
                    paused,
                    pausedReason = paused ? ProviderSyncPause.Reason : null,
                });
            })
            .WithName("GetSyncStatus")
            .WithSummary("When the last successful sync finished and the enforced minimum interval");

        // "Would make N calls" before a billable sync: one account listing plus one transactions page per account the active
        // connector feeds. Accounts pinned manual, or linked to another connector, are never fetched by this connector's sync.
        group.MapGet("/sync/estimate", async (
                IAccountRepository accounts,
                IAccountConnectorLinkStore links,
                FlowLedger.Integrations.Abstractions.IFinancialDataProvider primary,
                CancellationToken ct) =>
            {
                var activeIds = (await accounts.ListAsync(ct)).Where(a => a.IsActive).Select(a => a.AccountId.Value).ToHashSet();
                var fed = (await links.ListAsync(ct))
                    .Count(l => activeIds.Contains(l.AccountId)
                        && string.Equals(l.ConnectorId, primary.ProviderName, StringComparison.OrdinalIgnoreCase));
                return Results.Ok(new { activeAccounts = fed, estimatedProviderCalls = SyncCallEstimate.ForAccounts(fed) });
            })
            .WithName("GetSyncEstimate")
            .WithSummary("How many provider calls a sync would make right now: accounts fed by the active connector (no provider call is made)");

        group.MapPost("/sync", async (IFinancialSyncService syncService, HttpContext httpContext, CancellationToken ct) =>
        {
            try
            {
                var result = await syncService.SyncAsync(ct);
                return Results.Ok(result);
            }
            catch (SyncThrottledException ex)
            {
                httpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(ex.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return Results.Problem(title: "Synced recently", detail: ex.Message, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (SyncAlreadyRunningException ex)
            {
                return Results.Problem(title: "Sync already running", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (SyncPausedException ex)
            {
                // Not an error: nothing was called and nothing was spent. 200 with the paused marker so the UI can say why.
                return Results.Ok(new SyncResult(0, 0, 0, 0, Paused: true, PausedReason: ex.Message));
            }
            // Provider failures (user action, rate limit, outage, call budget) are mapped centrally by ProviderExceptionHandler.
        })
        .WithName("Sync")
        .WithSummary("Run a full/incremental financial sync for the current tenant")
        .RequireRateLimiting("write");

        return app;
    }
}
