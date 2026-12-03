using System.Globalization;
using FlowLedger.Infrastructure.DataSafety;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.Persistence;

/// <summary>
/// Hosted service that runs EF Core migrations automatically at startup
/// when the application is running in Development environment.
///
/// Production deployments should apply migrations via a dedicated migration
/// job or CI step, NOT through this service (guarded by IsDevelopment check).
///
/// This is registered via AddDatabaseMigrationService() — call that from the
/// API/Worker host startup only in Development.
/// </summary>
internal sealed partial class DatabaseMigrationService : IHostedService
{
    /// <summary>Advisory-lock name shared by every process that may apply migrations.</summary>

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DatabaseMigrationService> _logger;
    private readonly IConfiguration _config;

    public DatabaseMigrationService(
        IServiceProvider serviceProvider,
        ILogger<DatabaseMigrationService> logger,
        IConfiguration config)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _config = config;
    }

    /// <summary>Cross-process lock name: serialises concurrent starters (API replicas, rolling deploys) on one database.</summary>
    public const string LockName = "flowledger:migration";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var shards = _serviceProvider.GetService<Sharding.LedgerShards>(); // absent in bare hosts and tests: single database
        if (shards is { Enabled: true })
        {
            // ADR 0023 P5: every shard is migrated, in turn, each under its own advisory lock (locks are per database), after its own
            // verified pre-migration snapshot. A failure on any shard stops the run: the app must not start half-migrated.
            foreach (var shard in shards.All)
            {
                await using var shardDb = shards.HostFor(shard.Name).Create();
                await MigrateOneAsync(shardDb, shard.ConnectionString, shard.Name, cancellationToken);
            }

            return;
        }

        await using var scope = _serviceProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        await MigrateOneAsync(db, DatabaseDataSource.Resolve(_config, db.Database), null, cancellationToken);
    }

    private async Task MigrateOneAsync(FlowLedgerDbContext db, string? conn, string? shard, CancellationToken cancellationToken)
    {
        try
        {
            // One migrator at a time: the snapshot-then-migrate sequence is not safe to interleave, and a second
            // starter must see the finished schema rather than race it. The lock is session-scoped, so a crashed
            // starter releases it automatically.
            if (conn is null)
            {
                throw new InvalidOperationException("No connection string available for migrations.");
            }

            var waitSeconds = int.TryParse(_config["Database:MigrationLockTimeoutSeconds"], CultureInfo.InvariantCulture, out var w) && w > 0 ? w : 300;
            var lockName = shard is null or Sharding.LedgerShards.Primary ? LockName : $"{LockName}:{shard}";
            await using var migrationLock = await PostgresAdvisoryLock.AcquireAsync(conn, lockName, TimeSpan.FromSeconds(waitSeconds), cancellationToken);

            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count == 0)
            {
                LogEFCoreSchemaIsUp(_logger);
                await ApplyRowLevelSecurityAsync(db, cancellationToken);
                return;
            }

            LogPendingMigrationSToApply(_logger, pending.Count, pending[^1]);
            await RefuseUnconfirmedDestructiveAsync(db, pending, cancellationToken);
            await SnapshotBeforeMigratingAsync(db, conn, shard, cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            LogEFCoreMigrationsAppliedSuccessfully(_logger);
            await ApplyRowLevelSecurityAsync(db, cancellationToken);
        }
        catch (Exception ex)
        {
            LogFailedToApplyEFCore(_logger, ex);
            throw;
        }
    }

    /// <summary>
    /// ADR 0023 P3: with <c>TenantProtection:RowLevelSecurity</c> on, (re)applies the policies generated from the EF model. Idempotent and
    /// run after every migrate (also when nothing is pending), so a table added by a new migration is covered on the same run.
    /// Needs the table owner, i.e. the migration role. With the flag off this is a no-op.
    /// </summary>
    private async Task ApplyRowLevelSecurityAsync(FlowLedgerDbContext db, CancellationToken ct)
    {
        if (!Rls.RowLevelSecurityOptions.IsEnabled(_config))
        {
            return;
        }

        var sql = Rls.RowLevelSecuritySql.Generate(db.Model);
#pragma warning disable EF1002 // generated from the EF model, validated identifiers only, no request input
        await db.Database.ExecuteSqlRawAsync(sql, ct);
#pragma warning restore EF1002
        var tableCount = Rls.RowLevelSecuritySql.Tables(db.Model).Count;
        LogRowLevelSecurityApplied(_logger, tableCount);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Row-level security policies applied to {Tables} tenant tables.")]
    private static partial void LogRowLevelSecurityApplied(ILogger logger, int tables);

    /// <summary>
    /// Destructive-migration guard: on a database that already has applied migrations, refuses to continue when a pending
    /// migration drops tables/columns, narrows a column or deletes data, unless the operator confirmed it
    /// (<c>Database:AllowDestructiveMigrations=true</c> or <c>Database:ConfirmedDestructiveMigrations=&lt;id&gt;</c>).
    /// </summary>
    private async Task RefuseUnconfirmedDestructiveAsync(FlowLedgerDbContext db, IReadOnlyList<string> pending, CancellationToken ct)
    {
        if ((await db.Database.GetAppliedMigrationsAsync(ct)).Any() is false)
        {
            return; // brand-new database: nothing to destroy
        }

        var assembly = db.GetService<IMigrationsAssembly>();
        var destructive = DestructiveMigrationGuard.Scan(assembly, db.Database.ProviderName ?? string.Empty, pending);
        foreach (var (id, findings) in destructive)
        {
            if (DestructiveMigrationGuard.IsAllowed(_config, id))
            {
                LogDestructiveMigrationConfirmed(_logger, id);
                continue;
            }

            LogDestructiveMigrationRefused(_logger, id, string.Join("; ", findings));
            throw new InvalidOperationException(
                $"Migration '{id}' is destructive ({string.Join("; ", findings)}). Take a backup and set "
                + $"{DestructiveMigrationGuard.AllowKey}=true (or {DestructiveMigrationGuard.ConfirmedKey}={id}) to apply it.");
        }
    }

    /// <summary>
    /// Data-safety guard: when migrations are pending against a database that already has data, take and
    /// VERIFY a snapshot first. If that fails, startup aborts and nothing is migrated.
    /// Disable only with Backup:PreMigrationSnapshot=false (never do this against real data).
    /// </summary>
    private async Task SnapshotBeforeMigratingAsync(FlowLedgerDbContext db, string conn, string? shard, CancellationToken ct)
    {
        if (bool.TryParse(_config["Backup:PreMigrationSnapshot"], out var enabled) && !enabled)
        {
            return;
        }

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0 || applied.Count == 0)
        {
            return; // nothing to migrate, or brand-new database
        }

        var root = _config["Backup:Directory"] ?? DatabaseSnapshotService.DefaultBackupRoot();
        if (shard is not null and not Sharding.LedgerShards.Primary)
        {
            root = Path.Combine(root, "shard-" + shard); // each shard's snapshots are kept apart, like the scheduled backups
        }

        LogPendingMigrationSTakingA(_logger, pending.Count, pending[0]);
        var (dir, manifest) = await new DatabaseSnapshotService(conn)
            .CreateAsync(root, $"pre-migration to {pending[^1]}", "premigrate", ct);
        var totalRows = manifest.Tables.Sum(t => t.Rows);
        LogPreMigrationSnapshotOKTables(_logger, dir, manifest.Tables.Count, totalRows);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "EF Core schema is up to date; nothing to migrate.")]
    private static partial void LogEFCoreSchemaIsUp(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} pending migration(s) to apply (last: {Last}).")]
    private static partial void LogPendingMigrationSToApply(ILogger logger, int count, string last);

    [LoggerMessage(Level = LogLevel.Information, Message = "EF Core migrations applied successfully.")]
    private static partial void LogEFCoreMigrationsAppliedSuccessfully(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to apply EF Core migrations. Application may not function correctly.")]
    private static partial void LogFailedToApplyEFCore(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} pending migration(s) ({First}...); taking a verified snapshot first.")]
    private static partial void LogPendingMigrationSTakingA(ILogger logger, int count, string first);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destructive migration {Migration} confirmed by configuration.")]
    private static partial void LogDestructiveMigrationConfirmed(ILogger logger, string migration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refusing destructive migration {Migration}: {Findings}")]
    private static partial void LogDestructiveMigrationRefused(ILogger logger, string migration, string findings);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pre-migration snapshot OK -> {Dir} ({Tables} tables, {Rows} rows).")]
    private static partial void LogPreMigrationSnapshotOKTables(ILogger logger, string? dir, int tables, long rows);
}

public static class DatabaseMigrationExtensions
{
    /// <summary>
    /// Registers the <see cref="DatabaseMigrationService"/> as a hosted service.
    /// Call this ONLY in Development environments — it auto-migrates on startup.
    /// </summary>
    public static IServiceCollection AddDatabaseMigrationService(this IServiceCollection services)
    {
        services.AddHostedService<DatabaseMigrationService>();
        FlowLedger.Infrastructure.TenantDirectory.TenantDirectoryRegistration.AddDirectoryMigrationService(services); // no-op unless TenantProtection:Directory is on
        return services;
    }
}
