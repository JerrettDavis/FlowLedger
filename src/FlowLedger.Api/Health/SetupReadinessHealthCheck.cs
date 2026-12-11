using System.Globalization;
using FlowLedger.Application.Features.Setup;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FlowLedger.Api.Health;

/// <summary>
/// Readiness (#338): tells the operator, on <c>/ready</c> (JSON), which wizard steps are still open. It can only ever be Healthy or Degraded, never
/// Unhealthy: Degraded is HTTP 200, so no orchestrator or compose gate (<c>/health</c> gates web and worker start-up) pulls the API out of rotation,
/// which would also lock the operator out of the wizard that fixes it. Degraded is reserved for a mode that is switched on without the verified steps
/// it needs, and only when the operator has used the wizard (an installation configured purely by environment never touches it).
/// Optional steps and a wizard that is switched off are Healthy. A failure to read (the database is the Postgres check's verdict) is Healthy too.
/// </summary>
internal sealed class SetupReadinessHealthCheck(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration configuration) : IHealthCheck
{
    public const string Name = "setup-wizard";

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private HealthCheckResult _last;
    private DateTimeOffset _at = DateTimeOffset.MinValue;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // Anonymous endpoint: each probe would open the stored wizard values, so answers are shared for a few seconds like the other readiness checks.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var ttl = int.TryParse(configuration["Health:CacheSeconds"], CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
                ? TimeSpan.FromSeconds(seconds)
                : DefaultTtl;
            if (clock.GetUtcNow() - _at < ttl)
            {
                return _last;
            }

            _last = await ReadAsync(cancellationToken);
            _at = clock.GetUtcNow();
            return _last;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HealthCheckResult> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var readiness = await scope.ServiceProvider.GetRequiredService<SetupService>().GetReadinessAsync(ct);
            if (!readiness.Enabled)
            {
                return HealthCheckResult.Healthy("Setup wizard is switched off.");
            }

            var data = new Dictionary<string, object>
            {
                ["incompleteCount"] = readiness.IncompleteRequired.Count,
                ["incompleteSteps"] = readiness.IncompleteRequired.ToArray(),
                ["optionalIncompleteCount"] = readiness.IncompleteOptionalCount,
            };
            if (readiness.ModeIncomplete)
            {
                data["modeBlockers"] = readiness.ModeBlockers.ToArray();
                return HealthCheckResult.Degraded("A switched-on mode lacks verified setup steps.", data: data);
            }

            return HealthCheckResult.Healthy(readiness.IncompleteRequired.Count == 0 ? "Setup complete." : "Setup has open steps.", data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return HealthCheckResult.Healthy("Setup state could not be read.");
        }
    }
}
