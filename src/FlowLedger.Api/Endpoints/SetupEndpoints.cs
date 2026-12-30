using FlowLedger.Api.Auth;
using FlowLedger.Application.Features.Setup;
using Microsoft.AspNetCore.Http.Metadata;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// The operator setup wizard (#297). Every route here requires the household (operator) policy: any other tenant gets 403 before any work is done, and
/// <c>Setup:Enabled=false</c> turns the whole group into 404. Secrets go in through PUT /steps/{id} and are never returned by anything: a field comes back
/// as "set" or not, a generated key is returned exactly once by the generate call (with <c>Cache-Control: no-store</c>). No endpoint logs a body.
/// </summary>
internal static class SetupEndpoints
{
    internal sealed record SaveStepRequest(Dictionary<string, string?>? Values);

    internal sealed record LiveConfirmationRequest(bool Confirmed, string? Phrase);

    internal sealed record KeyBackupRequest(string? KeyId, string? ReadBack = null);

    internal sealed record ProvisionStripeRequest(bool? DryRun, bool? ReplaceWebhook);

    internal sealed record TestEmailRequest(string? To);

    internal sealed record EmailDnsRequest(string? DkimSelector);

    internal sealed record SetModeRequest(string? SignupMode, string? BillingMode);

    /// <summary>The pasted escrow copies. They are checked in memory and discarded: never stored, logged, audited or echoed.</summary>
    internal sealed record ProveEscrowRequest(string? Kek, string? DirectoryKey)
    {
        public override string ToString() => "ProveEscrowRequest { key material redacted }";
    }

    internal sealed record RemoveDuplicateRequest(Guid TenantId, string? Confirmation);

    internal static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/setup").WithTags("Setup").RequireRateLimiting("api")
            .RequireAuthorization(HouseholdPolicy.Name)
            .AddEndpointFilter<SetupEnabledFilter>()
            .WithMetadata(new RequestSizeLimitMetadata(ApiLimits.SetupBodyBytes));

        group.MapGet("", async (SetupService setup, CancellationToken ct) => Results.Ok(await setup.GetOverviewAsync(ct)))
            .WithName("GetSetupOverview")
            .WithSummary("Every wizard step with its status, fields (secrets only as set / not set) and the readiness gates");

        group.MapGet("/steps/{stepId}", async (string stepId, SetupService setup, CancellationToken ct) => Map(await setup.GetStepAsync(stepId, ct)))
            .WithName("GetSetupStep")
            .WithSummary("One wizard step");

        group.MapPut("/steps/{stepId}", async (string stepId, SaveStepRequest request, SetupService setup, CancellationToken ct) =>
                Map(await setup.SaveAsync(stepId, request.Values ?? [], ct)))
            .WithName("SaveSetupStep")
            .WithSummary("Save field values (null keeps, empty clears; secrets are stored encrypted and never returned)")
            .RequireRateLimiting("write");

        group.MapPost("/steps/{stepId}/verify", async (string stepId, SetupService setup, CancellationToken ct) => Map(await setup.VerifyAsync(stepId, ct)))
            .WithName("VerifySetupStep")
            .WithSummary("Run the step's read-only check against the effective values")
            .RequireRateLimiting("write");

        group.MapPost("/steps/{stepId}/live-check", async (string stepId, HttpContext http, SetupService setup, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Map(await setup.LiveCheckAsync(stepId, ct));
            })
            .WithName("LiveCheckSetupStep")
            .WithSummary("Run a provider step's read-only live check (SimpleFIN, MX, Quiltt, Turnstile, social sign-in) and keep its non-secret, dated result")
            .RequireRateLimiting("write");

        group.MapPost("/stripe/live-confirmation", async (LiveConfirmationRequest request, SetupService setup, CancellationToken ct) =>
                Map(await setup.SetLiveConfirmationAsync(request.Confirmed, request.Phrase, ct)))
            .WithName("ConfirmSetupLive")
            .WithSummary("Confirm (typed phrase) or withdraw that live-mode Stripe keys are intended")
            .RequireRateLimiting("write");

        group.MapPost("/stripe/provision", async (ProvisionStripeRequest? request, StripeProvisioningService provisioning, CancellationToken ct) =>
                Map(await provisioning.RunAsync(request?.DryRun ?? true, request?.ReplaceWebhook ?? false, ct)))
            .WithName("ProvisionSetupStripe")
            .WithSummary("Create the Stripe products, prices, webhook endpoint and portal configuration from the billing catalogue (idempotent; dry run by default)")
            .RequireRateLimiting("write");

        group.MapPost("/smtp/test-send", async (TestEmailRequest request, SmtpDiagnosticsService email, CancellationToken ct) => Map(await email.SendTestAsync(request.To, ct)))
            .WithName("SendSetupTestEmail")
            .WithSummary("Send one real test message through the saved SMTP settings to an address the operator names")
            .RequireRateLimiting("write");

        group.MapPost("/smtp/dns-check", async (EmailDnsRequest? request, SmtpDiagnosticsService email, CancellationToken ct) => Map(await email.CheckDnsAsync(request?.DkimSelector, ct)))
            .WithName("CheckSetupEmailDns")
            .WithSummary("Check the From domain's SPF, DKIM and DMARC records and return the records to add")
            .RequireRateLimiting("write");

        group.MapPost("/keys/{purpose}/generate", async (string purpose, HttpContext http, SetupService setup, CancellationToken ct) =>
            {
                var result = await setup.GenerateKeyAsync(purpose, ct);
                http.Response.Headers.CacheControl = "no-store";
                return Map(result);
            })
            .WithName("GenerateSetupKey")
            .WithSummary("Generate a key and return it exactly once (the wizard stores only its fingerprint)")
            .RequireRateLimiting("write");

        group.MapPost("/keys/{purpose}/confirm-backup", async (string purpose, KeyBackupRequest request, SetupService setup, CancellationToken ct) =>
                Map(await setup.ConfirmKeyBackupAsync(purpose, request.KeyId, request.ReadBack, ct)))
            .WithName("ConfirmSetupKeyBackup")
            .WithSummary("Record that the generated key was saved somewhere safe")
            .RequireRateLimiting("write");

        // Onboarding hub (#338): every step and rehearsal in dependency order with the one next action. A read-only view over the two overviews above.
        group.MapGet("/hub", async (HttpContext http, SetupHubService hub, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await hub.GetAsync(ct));
            })
            .WithName("GetSetupHub")
            .WithSummary("The onboarding hub: every wizard step and rehearsal in dependency order, with status, blockers and the next action");

        // Pre-flight rehearsals hub (#338). Stripe and email run through their own routes above; every answer here is no-store.
        group.MapGet("/rehearsals", async (HttpContext http, RehearsalService rehearsals, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await rehearsals.GetOverviewAsync(ct));
            })
            .WithName("GetSetupRehearsals")
            .WithSummary("The four pre-flight rehearsals in dependency order, each with its stored result");

        group.MapPost("/rehearsals/escrow/prove", async (ProveEscrowRequest request, HttpContext http, RehearsalService rehearsals, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Map(await rehearsals.ProveEscrowAsync(request.Kek, request.DirectoryKey, ct));
            })
            .WithName("ProveSetupEscrow")
            .AddEndpointFilter<DataAdminLoopbackFilter>()
            .WithSummary("Prove a pasted escrow copy of the KEK (and optionally the directory key); the pasted values are never stored, logged or returned")
            .RequireRateLimiting("write");

        group.MapPost("/rehearsals/duplicates/detect", async (HttpContext http, RehearsalService rehearsals, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Map(await rehearsals.DetectDuplicatesAsync(ct));
            })
            .WithName("DetectSetupDuplicateTenant")
            .AddEndpointFilter<DataAdminLoopbackFilter>()
            .WithSummary("Read-only: find tenants that mirror each other (ADR 0014)")
            .RequireRateLimiting("write");

        group.MapPost("/rehearsals/duplicates/snapshot", async (HttpContext http, RehearsalService rehearsals, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Map(await rehearsals.SnapshotAsync(ct));
            })
            .WithName("SnapshotSetupDuplicateTenant")
            .AddEndpointFilter<DataAdminLoopbackFilter>()
            .WithSummary("Take a verified backup and restore drill now (the same code as backup-now)")
            .RequireRateLimiting("write");

        group.MapPost("/rehearsals/duplicates/remove", async (RemoveDuplicateRequest request, HttpContext http, RehearsalService rehearsals, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Map(await rehearsals.RemoveDuplicateAsync(request.TenantId, request.Confirmation, ct));
            })
            .WithName("RemoveSetupDuplicateTenant")
            .AddEndpointFilter<DataAdminLoopbackFilter>()
            .WithSummary("Erase one detected duplicate tenant: needs the escrow proof, the typed confirmation token and a verified backup from the last hour")
            .RequireRateLimiting("write");

        group.MapPut("/mode", async (SetModeRequest request, SetupService setup, CancellationToken ct) =>
                Map(await setup.SetModeAsync(request.SignupMode, request.BillingMode, ct)))
            .WithName("SetSetupMode")
            .WithSummary("Choose the Signup and Billing modes; refused until the readiness gate for the mode is met")
            .RequireRateLimiting("write");

        return app;
    }

    private static IResult Map<T>(SetupResult<T> result) =>
        result.Ok
            ? Results.Ok(result.Value)
            : Results.Problem(title: result.Title, detail: result.Detail, statusCode: result.Status);

    /// <summary>Request size limit as endpoint metadata (the minimal-API form of <c>[RequestSizeLimit]</c>).</summary>
    private sealed class RequestSizeLimitMetadata(long maxBytes) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize { get; } = maxBytes;
    }

    /// <summary>Answers 404 for every setup route when <c>Setup:Enabled=false</c> (it runs after authorization, so a non-operator still sees 403).</summary>
    internal sealed class SetupEnabledFilter(ISetupHost host) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var request = context.HttpContext.Request;
            if (!host.Enabled || (host.FossMode && (request.Path.StartsWithSegments("/api/setup/stripe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.RouteValues["stepId"] as string, SetupRegistry.Stripe, StringComparison.OrdinalIgnoreCase))))
            {
                return Results.NotFound();
            }

            return await next(context);
        }
    }
}
