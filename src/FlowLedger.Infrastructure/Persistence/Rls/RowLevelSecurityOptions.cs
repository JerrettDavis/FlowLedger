using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.Persistence.Rls;

/// <summary>ADR 0023 P3 switches. Everything defaults to off: with the flag unset the application behaves exactly as before.</summary>
internal static class RowLevelSecurityOptions
{
    /// <summary><c>TenantProtection:RowLevelSecurity</c>: set the per-connection tenant and apply the generated policies after migrating.</summary>
    public const string FlagKey = "TenantProtection:RowLevelSecurity";

    /// <summary>
    /// <c>ConnectionStrings:flowledger-migrator</c>: optional separate (table owner / DDL) role used only by <c>--migrate</c>, so the
    /// runtime role can be a plain login without BYPASSRLS, DDL or ownership.
    /// </summary>
    public const string MigratorConnectionName = "flowledger-migrator";

    /// <summary>
    /// <c>ConnectionStrings:flowledger-drill</c> (#320): optional separate role for the restore drill, which must create and drop a scratch database
    /// (CREATEDB) and <c>SET session_replication_role</c> (superuser, or <c>GRANT SET ON PARAMETER</c> on PG15+). Unset falls back to the runtime role.
    /// </summary>
    public const string DrillConnectionName = "flowledger-drill";

    /// <summary><c>ConnectionStrings:flowledger-drill-shard-&lt;name&gt;</c>: the same, for one non-primary ledger shard.</summary>
    public const string DrillShardPrefix = "flowledger-drill-shard-";

    /// <summary><c>ConnectionStrings:flowledger-drill-directory</c>: the drill role for the tenant directory database. Never falls back to the ledger drill role.</summary>
    public const string DirectoryDrillConnectionName = "flowledger-drill-directory";

    public static IReadOnlyDictionary<string, string> ShardDrillConnections(IConfiguration configuration) =>
        configuration.GetSection("ConnectionStrings").GetChildren()
            .Where(c => c.Key.StartsWith(DrillShardPrefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Value))
            .ToDictionary(c => c.Key[DrillShardPrefix.Length..], c => c.Value!, StringComparer.OrdinalIgnoreCase);

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue(FlagKey, false);
}
