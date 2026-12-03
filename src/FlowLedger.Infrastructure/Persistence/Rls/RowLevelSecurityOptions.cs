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

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue(FlagKey, false);
}
