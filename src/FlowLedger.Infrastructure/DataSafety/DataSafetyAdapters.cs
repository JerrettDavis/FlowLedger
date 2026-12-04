using FlowLedger.Application.Features.DataSafety;
using FlowLedger.Infrastructure.HostStores;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.DataSafety;

/// <summary>Reads backup history, job history and billable provider usage for the Data page (host-wide; no tenant data).</summary>
internal sealed class DataSafetyReader(
    BackupRunStore backups, ProviderCallLedger ledger, IJobRunStore jobRuns, DataEnvironmentState environment, BackupSettings settings, IConfiguration configuration)
    : IDataSafetyReader
{
    private const string Provider = FlowLedger.Integrations.Abstractions.ConnectorIds.Mx;

    private const int DefaultDailyBudget = 500;
    private const int DefaultMonthlyBudget = 5000;

    public string Environment => environment.Current?.ToString().ToLowerInvariant() ?? "unknown";

    public bool OffsiteConfigured => settings.OffsiteConfigured;

    public async Task<IReadOnlyList<BackupRunView>> RecentBackupsAsync(int limit, CancellationToken ct = default) =>
        (await backups.RecentAsync(limit, ct))
        .Select(r => new BackupRunView(r.Ok, r.StartedUtc, r.FinishedUtc, r.SnapshotDir, r.Rows, r.OffsiteOk, r.OffsiteDetail, r.DrillOk, r.Error, RestoreDrillSummary.ToView(r.Drill)))
        .ToList();

    public async Task<IReadOnlyList<JobRunView>> RecentJobRunsAsync(int limit, CancellationToken ct = default) =>
        (await jobRuns.RecentAsync(limit, ct))
        .Select(r => new JobRunView(r.Job, r.StartedUtc, r.FinishedUtc, r.Success, r.Error, r.Attempt))
        .ToList();

    public async Task<ProviderUsageView> ProviderUsageAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        var usage = await ledger.GetUsageAsync(Provider, nowUtc, ct);
        return new ProviderUsageView(
            Provider, usage.CallsToday, usage.CallsThisMonth,
            configuration.GetValue("Mx:Provider:DailyCallBudget", DefaultDailyBudget),
            configuration.GetValue("Mx:Provider:MonthlyCallBudget", DefaultMonthlyBudget),
            configuration.GetValue("Mx:Provider:CallsPaused", false),
            usage.ByEndpoint.Select(e => new ProviderEndpointUsageView(e.Method, e.Path, e.Calls)).ToList());
    }
}

/// <summary>Whole-database export and import over <see cref="SnapshotImport"/>; the working folders come from <see cref="BackupSettings"/>, never from a request.</summary>
internal sealed class DataArchive(
    IConfiguration configuration, BackupSettings settings, FlowLedger.Infrastructure.Encryption.Columns.ColumnExportDecryptor? decryptor = null,
    FlowLedger.Infrastructure.Sharding.LedgerShards? shards = null,
    FlowLedger.Infrastructure.Sharding.ITenantShardResolver? resolver = null) : IDataArchive
{
    // ADR 0023 P5: an export bundle or an import is one database's worth of rows. With sharding on, a tenant's rows are on its shard and the
    // host-wide rows (login, registry) on primary, so a single-connection bundle would silently be incomplete (or land on the wrong shard).
    // Import and the whole-database export stay refused; a single tenant's export is shard-aware (#337). Per-shard snapshots (Backup) and the tenant-move tool cover the rest.
    private void RefuseWhenSharded()
    {
        if (shards is { Enabled: true })
        {
            throw new NotSupportedException("Data export and import are not available while TenantProtection:Sharding is on: use the per-shard snapshots and the shard-move tool.");
        }
    }

    public async Task<string> ExportAsync(Guid? onlyTenant, CancellationToken ct = default)
    {
        var exports = Path.Combine(settings.BackupRoot, "exports");
        if (shards is { Enabled: true })
        {
            // #337: ONE tenant's export works on a sharded install (its shard plus the host-wide rows on primary). The whole-database dump stays refused.
            if (onlyTenant is not { } tenant || resolver is null)
            {
                throw new NotSupportedException("A whole-database export is not available while TenantProtection:Sharding is on.");
            }

            var shard = await resolver.ResolveAsync(tenant, ct);
            var primary = shards.PrimaryConnectionString;
            return shard == FlowLedger.Infrastructure.Sharding.LedgerShards.Primary
                ? await SnapshotImport.ExportScopedZipAsync(primary, exports, tenant, decryptor, ct)
                : await SnapshotImport.ExportTenantAcrossShardsAsync(shards.ConnectionString(shard), primary, exports, tenant, decryptor, ct);
        }

        return await SnapshotImport.ExportScopedZipAsync(Connection(), exports, onlyTenant, decryptor, ct);
    }

    public async Task<DataImportOutcome> ImportAsync(Stream zip, CancellationToken ct = default)
    {
        RefuseWhenSharded();
        var result = await SnapshotImport.ImportZipAsync(Connection(), zip, Path.Combine(settings.BackupRoot, "imports"), ct);
        return new DataImportOutcome(result.Ok, result.Problems, result);
    }

    private string Connection() => shards?.PrimaryConnectionString ?? configuration.GetConnectionString("flowledger")!;
}
