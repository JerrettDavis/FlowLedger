using System.Text.RegularExpressions;

namespace FlowLedger.Architecture.Tests;

/// <summary>
/// ADR 0023 P5: with sharding on, a ledger connection opened outside the router lands on the wrong database. Every way of opening one
/// (the raw connection string, a bare Npgsql connection, the unscoped raw helper, a data-source lookup, a context built by hand) is therefore
/// banned outside an allow-list, and every allow-listed file says why it is safe. The list is a ratchet: a stale entry fails, and a new file
/// that needs a ledger connection must either use <c>LedgerShards</c> / <c>ShardedContexts</c> or be added here with a justification a
/// reviewer can check.
/// </summary>
public sealed class ShardRoutingRuleTests
{
    private static readonly string Root = FindRepoRoot();

    private static readonly Regex[] Banned =
    [
        new(@"GetConnectionString\(""flowledger""\)", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"new\s+NpgsqlConnection\(", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"OpenUnscopedAsync\(", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"new\s+HostDb\(", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"\bUseNpgsql\(", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"Get(Required)?Service<(Npgsql\.)?NpgsqlDataSource>", RegexOptions.None, TimeSpan.FromSeconds(2)),
        new(@"new\s+FlowLedgerDbContext\(", RegexOptions.None, TimeSpan.FromSeconds(2)),
    ];

    /// <summary>File (repo-relative) to the reason it may open a database connection itself.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        // The router and its registration.
        ["src/FlowLedger.Infrastructure/Sharding/LedgerShards.cs"] = "the router: builds the per-shard data sources",
        ["src/FlowLedger.Infrastructure/Sharding/ShardingSettings.cs"] = "reads the primary connection string to validate the shard set",
        ["src/FlowLedger.Infrastructure/DependencyInjection.cs"] = "registration: the primary data source singleton and the one place context options are assembled",
        ["src/FlowLedger.Infrastructure/Persistence/HostDb.cs"] = "host-wide context factory; built over a shard's data source by LedgerShards.HostFor",
        ["src/FlowLedger.Infrastructure/Persistence/DatabaseDataSource.cs"] = "data source construction helper used by the router",
        ["src/FlowLedger.Infrastructure/Persistence/FlowLedgerDbContextFactory.cs"] = "design-time factory for dotnet ef",
        ["src/FlowLedger.Infrastructure/Persistence/PostgresAdvisoryLock.cs"] = "dedicated lock connection on the connection string it is given (per shard for migrations, primary for mutexes)",
        ["src/FlowLedger.Infrastructure/Persistence/Rls/RlsSession.cs"] = "raw unscoped helper; callers pass an explicit (per-shard) connection string",

        // Not the ledger.
        ["src/FlowLedger.Identity/IdentityRegistration.cs"] = "the identity store is its own database",
        ["src/FlowLedger.Identity/IdentityStoreDesignTimeFactory.cs"] = "the identity store is its own database",
        ["src/FlowLedger.Infrastructure/TenantDirectory/DirectoryDbContext.cs"] = "the directory store is its own database",
        ["src/FlowLedger.Infrastructure/TenantDirectory/TenantDirectorySupport.cs"] = "reads the ledger string only to prove the directory is a different store",

        // Host-wide tables: primary shard by design.
        ["src/FlowLedger.Infrastructure/HostStores/ProviderCallLedger.cs"] = "host-wide provider call ledger: primary only",
        ["src/FlowLedger.Infrastructure/HouseholdTenantBootstrap.cs"] = "host-wide household id bootstrap (system_settings): primary only",
        ["src/FlowLedger.Infrastructure/Setup/SetupSecretResealer.cs"] = "host-wide setup values: primary only",
        ["src/FlowLedger.Infrastructure/Setup/SetupConfiguration.cs"] = "operator setup wizard reads host-wide state: primary only",
        ["src/FlowLedger.Infrastructure/DataSafety/DataEnvironmentGuard.cs"] = "host-wide data-environment marker: primary only (shards use LedgerShards.PrimaryConnectionString)",
        ["src/FlowLedger.Worker/Scheduling/JobExclusion.cs"] = "cross-process job mutex: a pure advisory lock, one fixed database (primary)",
        ["src/FlowLedger.Worker/WorkerConfigValidator.cs"] = "checks the setting is present; opens nothing",

        // Whole-database consumers: the connection string / data source is handed in, one call per shard.
        ["src/FlowLedger.Infrastructure/Health/ReadinessChecks.cs"] = "probes: iterate LedgerShards when sharding is on; backup freshness reads the host-wide table on primary",
        ["src/FlowLedger.Infrastructure/DataSafety/DatabaseSnapshotService.cs"] = "one snapshot per connection string given (per shard)",
        ["src/FlowLedger.Infrastructure/DataSafety/SnapshotRestoreDrill.cs"] = "one drill per connection string given (per shard); scratch database on the same server",
        ["src/FlowLedger.Infrastructure/DataSafety/SnapshotImport.cs"] = "import/export: refused by DataArchive while sharding is on",
        ["src/FlowLedger.Infrastructure/DataSafety/SecretReencryptor.cs"] = "one pass per connection string given (the endpoint loops the shards)",
        ["src/FlowLedger.Infrastructure/DataSafety/DataRetention.cs"] = "prunes every connection string given (one per shard)",
        ["src/FlowLedger.Infrastructure/DataSafety/PostgresVersionGuard.cs"] = "version probe on a connection string given (every shard when sharded)",
        ["src/FlowLedger.Infrastructure/DataSafety/DataSafetyAdapters.cs"] = "export/import archive on the primary string; refuses when sharded",
        ["src/FlowLedger.Infrastructure/DataSafety/BackupRunner.cs"] = "BackupRunStore: host-wide backup history on primary",
        ["src/FlowLedger.Infrastructure/Encryption/ProtectionStateGuard.cs"] = "checks every shard's data source (the injected primary one is only a presence gate)",

        ["src/FlowLedger.Infrastructure/Sync/EfWebhookTenantResolver.cs"] = "contexts are supplied per shard by ShardedContexts",
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FlowLedger.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (FlowLedger.slnx) not found.");
    }

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"));

    private static string Rel(string file) => Path.GetRelativePath(Root, file).Replace('\\', '/');

    private static List<string> Offenders() => [.. SourceFiles()
        .Where(f => { var text = File.ReadAllText(f); return Banned.Any(p => p.IsMatch(text)); })
        .Select(Rel)
        .Order(StringComparer.Ordinal)];

    [Fact]
    public void Nothing_outside_the_allow_list_opens_a_ledger_connection_itself()
    {
        var unlisted = Offenders().Where(f => !Allowed.ContainsKey(f)).ToList();

        Assert.True(
            unlisted.Count == 0,
            "These files open a database connection or build a ledger context without going through the shard router (LedgerShards / ShardedContexts): "
            + string.Join(", ", unlisted)
            + ". Route them, or add them to the allow-list with a justification (ADR 0023 P5).");
    }

    [Fact]
    public void The_allow_list_has_no_stale_entries()
    {
        var offenders = Offenders().ToHashSet(StringComparer.Ordinal);
        var stale = Allowed.Keys.Where(k => !offenders.Contains(k)).Order(StringComparer.Ordinal).ToList();

        Assert.True(stale.Count == 0, "Allow-listed files that no longer open a connection (remove them): " + string.Join(", ", stale));
    }

    [Fact]
    public void Every_allow_list_entry_states_its_reason()
    {
        Assert.All(Allowed, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"{kv.Key} has no justification."));
    }
}
