using FlowLedger.Api.Auth;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using Microsoft.AspNetCore.Mvc;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// The hosted-mode plugin host allowlist. A tenant submits a server for validation and sees only its own submissions; the operator (household
/// tenant, Owner role) sees the queue with the automated check results and approves, rejects or revokes. Rejecting or revoking puts every tenant's
/// connection to that host into "needs attention" (data kept). The allowlist store exists only when <c>TenantProtection:Directory</c> is on; without it
/// every route answers 404 "unavailable" (and the gate allows official hosts only). The tenant routes also answer 404 while the plugin itself is
/// turned off (its connection does not report Enabled, e.g. <c>InvoiceNinja__Enabled=false</c>), and a submission is refused (503 "paused") while
/// the plugin's kill switch is on, so no probe is sent and nothing is recorded.
/// </summary>
internal static class PluginHostEndpoints
{
    /// <summary>Submitting again within this window returns the stored result instead of probing the server again.</summary>
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromMinutes(10);

    /// <summary>The server-owned time a claimed probe (and recording its result) may take; below the claim's lease, so a slow probe never overlaps another.</summary>
    internal static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(60);

    /// <summary>The server-owned time for recording a claimed probe's result and its automatic approval (two single-row directory updates).</summary>
    internal static readonly TimeSpan RecordBudget = TimeSpan.FromSeconds(10);

    internal sealed record HostRequestBody(string? Url);

    internal sealed record HostDecisionBody(string? PluginId, string? Host, string? Status, string? Reason);

    internal static IEndpointRouteBuilder MapPluginHostEndpoints(this IEndpointRouteBuilder group)
    {
        var requests = group.MapGroup("/plugins/{pluginId}/hosts").AddEndpointFilter(PluginEndpoints.PluginErrorsAsync);

        requests.MapPost("", async (string pluginId, HostRequestBody body, IPluginRegistry registry, [FromServices] IIntegrationHostStore? store,
            IHostProbe probe, IntegrationHostOptions options, TimeProvider clock, IHostApplicationLifetime lifetime, HttpContext http, CancellationToken ct) =>
        {
            if (store is null)
            {
                return Unavailable();
            }

            if (registry.Find(pluginId) is not { RequiresHostAllowlist: true } plugin
                || await PluginEndpoints.EnabledConnectionAsync(registry, plugin.Id, http, ct) is not { } connection)
            {
                return Results.NotFound();
            }

            // The probe is an outbound call for this plugin: the plugin's kill switch stops it, and nothing is recorded.
            if (connection.CallsPaused)
            {
                return Results.Problem(title: "paused", detail: $"Calls to {plugin.DisplayName} are paused on this installation. Nothing was sent or recorded.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var decision = await store.RequestAsync(plugin.Id, body.Url ?? "", ct);

            // One probe per host per interval, however many submit at once and in however many API processes: the store hands out one atomic
            // claim. Everyone else gets the stored answer (with probeInProgress while the claimer is still waiting for the server).
            if (decision.Status == HostStatus.Pending
                && await store.TryClaimProbeAsync(plugin.Id, decision.Host, ProbeInterval, IntegrationHostLimits.ProbeLease, ct) is { } claim)
            {
                // The probe runs on the server's own budget, not the caller's: a caller who hangs up once the probe has gone out must not get the
                // claim back (abort-and-resubmit would otherwise send unlimited probes). It still stops at the deadline or at shutdown.
                using var budget = new CancellationTokenSource(ProbeBudget, clock);
                using var server = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, lifetime.ApplicationStopping);
                HostProbeResult result;
                try
                {
                    result = await probe.ProbeAsync(plugin.Id, decision.Host, server.Token);
                }
                catch (HostProbeNotSentException)
                {
                    // Nothing reached the server and nothing is recorded: free the host for the next submission at once.
                    await store.ReleaseProbeAsync(plugin.Id, decision.Host, claim, CancellationToken.None);
                    throw;
                }
                catch (Exception)
                {
                    // The request may have reached the server: the attempt is recorded as a failed check, so the cooldown starts as for any result.
                    result = new HostProbeResult(false, false, false, false, "The automated check could not finish. Submit again later.");
                }

                // Recording the attempt (which ends the claim and starts the cooldown) and the automatic approval get their own bounded,
                // server-owned budget: never the probe's token, which is already cancelled when the probe ran into its deadline, and never the
                // caller's, who may have hung up while an all-passing probe finished.
                using var record = new CancellationTokenSource(RecordBudget, clock);
                using var finish = CancellationTokenSource.CreateLinkedTokenSource(record.Token, lifetime.ApplicationStopping);
                await store.RecordProbeAsync(plugin.Id, decision.Host, result, finish.Token);

                if (options.AutoApprove && result.AllPassed)
                {
                    // Pending-to-Approved only: an operator who rejected or revoked the host while the probe ran keeps the last word.
                    await store.ApproveIfPendingAsync(plugin.Id, decision.Host, "Approved automatically: every automated check passed.", finish.Token);
                }

                decision = await store.FindAsync(plugin.Id, decision.Host, ct) ?? decision with { Probe = result };
            }
            else if (decision.Status == HostStatus.Pending)
            {
                decision = await store.FindAsync(plugin.Id, decision.Host, ct) ?? decision;
            }

            return Results.Ok(Dto(decision));
        }).WithName("RequestPluginHost").WithSummary("Submit a server for validation (runs the automated checks; approval is the operator's)")
            .RequireRateLimiting("write");

        requests.MapGet("", async (string pluginId, IPluginRegistry registry, [FromServices] IIntegrationHostStore? store, HttpContext http, CancellationToken ct) =>
            store is null ? Unavailable()
            : registry.Find(pluginId) is not { RequiresHostAllowlist: true } plugin
                || await PluginEndpoints.EnabledConnectionAsync(registry, plugin.Id, http, ct) is null ? Results.NotFound()
            : Results.Ok((await store.MineAsync(plugin.Id, ct)).Select(Dto)))
            .WithName("MyPluginHosts").WithSummary("This tenant's own server submissions and their decisions");

        var operatorGroup = group.MapGroup("/hosts").RequireAuthorization(HouseholdPolicy.Name).AddEndpointFilter(PluginEndpoints.PluginErrorsAsync);

        operatorGroup.MapGet("/pending", async ([FromServices] IIntegrationHostStore? store, CancellationToken ct) =>
            store is null ? Unavailable() : Results.Ok((await store.PendingAsync(ct)).Select(Dto)))
            .WithName("PendingPluginHosts").WithSummary("Operator queue: servers awaiting a decision, with the automated check results");

        operatorGroup.MapPost("/decide", async (HostDecisionBody body, IPluginRegistry registry, [FromServices] IIntegrationHostStore? store,
            IPluginHostRevocation revocation, IPluginHostLock locks, CancellationToken ct) =>
        {
            if (store is null)
            {
                return Unavailable();
            }

            if (registry.Find(body.PluginId ?? "") is not { RequiresHostAllowlist: true } plugin)
            {
                return Invalid("pluginId", "Unknown plugin, or one that does not use the host allowlist.");
            }

            if (!Enum.TryParse<HostStatus>(body.Status, ignoreCase: true, out var status) || !Enum.IsDefined(status)
                || status is not (HostStatus.Approved or HostStatus.Rejected or HostStatus.Revoked))
            {
                return Invalid("status", "Choose Approved, Rejected or Revoked.");
            }

            if (!IntegrationHost.TryNormalize(body.Host, allowNonDefaultPorts: true, out var host, out var error))
            {
                return Invalid("host", error!);
            }

            if ((await store.FindAsync(plugin.Id, host!, ct))?.Status == HostStatus.Official)
            {
                return Invalid("host", "An official host is part of the plugin and cannot be approved, rejected or revoked.");
            }

            // Decide and mark under the host's lock, which a connection saving itself also takes: the operator's decision always wins.
            var marked = await PluginHostDecisions.DecideAsync(store, revocation, locks, plugin, host!, status, body.Reason, ct);
            return Results.Ok(new { pluginId = plugin.Id, host, status = status.ToString(), connectionsMarked = marked });
        }).WithName("DecidePluginHost").WithSummary("Operator: approve, reject or revoke a server (reject/revoke disconnects its connections, data kept)")
            .RequireRateLimiting("write");

        return group;
    }

    private static IResult Unavailable() =>
        Results.Problem(title: "unavailable", detail: IntegrationHostGate.UnavailableReason, statusCode: StatusCodes.Status404NotFound);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] }, detail: message, statusCode: StatusCodes.Status422UnprocessableEntity);

    private static object Dto(HostDecision d) => new
    {
        pluginId = d.PluginId,
        host = d.Host,
        status = d.Status.ToString(),
        reason = d.Reason,
        decidedAt = d.DecidedAt,
        probe = d.Probe is null ? null : new
        {
            reachable = d.Probe.Reachable,
            tlsValid = d.Probe.TlsValid,
            publicAddressesOnly = d.Probe.PublicAddressesOnly,
            fingerprint = d.Probe.Fingerprint,
            allPassed = d.Probe.AllPassed,
            detail = d.Probe.Detail,
        },
        probedAt = d.ProbedAt,
        probeInProgress = d.ProbeInProgress,
    };
}
