using FlowLedger.Application.Features.Users;
using Quartz;

namespace FlowLedger.Worker.Jobs;

/// <summary>
/// Purges accounts whose deletion grace period has ended (#316): crypto-shred (destroy the tenant's keys) and erase its rows, then remove its
/// directory logins. Registered only when <c>AccountLifecycle:SelfDelete:Enabled</c> is true. A tenant that fails stays pending and is retried by
/// the next hourly pass (the purge is idempotent).
/// </summary>
[DisallowConcurrentExecution]
internal sealed partial class ScheduledAccountPurgeJob(IServiceProvider services, ILogger<ScheduledAccountPurgeJob> logger) : IJob
{
    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
        => FlowLedger.Worker.Scheduling.JobTrace.RunAsync(context, logger, ExecuteCoreAsync, cancellationToken);

    private async ValueTask ExecuteCoreAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<PurgeDueAccountsHandler>().HandleAsync(ct);
        foreach (var purged in result.Purged)
        {
            LogPurged(purged.TenantId, purged.Shredded, purged.KeyVersionsDestroyed, purged.RowsDeleted);
        }

        if (result.Failed.Count > 0)
        {
            throw new JobExecutionException($"{result.Failed.Count} account purge(s) failed; they stay pending and are retried by the next pass.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {TenantId} purged (keys destroyed: {Shredded}, key versions {Keys}, rows {Rows}).")]
    private partial void LogPurged(Guid tenantId, bool shredded, int keys, int rows);
}
