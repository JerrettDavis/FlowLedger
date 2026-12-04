using System.Globalization;
using System.Text;
using FlowLedger.Infrastructure.HostStores;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FlowLedger.Infrastructure.Persistence.Rls;

/// <summary>
/// ADR 0023 P3: generates the Postgres row-level-security DDL from the EF model, never by hand. The set of tables comes from
/// <see cref="TenantDataCatalog.FromModel"/> (every non-owned root entity with a <c>TenantId</c>), the same list tenant erasure and
/// export use, so a new tenant-owned entity is covered automatically and the architecture test fails the build if the checked-in
/// artifact drifts from the model. The output is deterministic (ordered by table name, LF endings, no timestamps) and idempotent
/// (safe to run on every migration).
/// </summary>
internal static class RowLevelSecuritySql
{
    /// <summary>Session setting holding the current tenant id (set by <see cref="TenantRlsConnectionInterceptor"/>).</summary>
    public const string TenantSetting = "app.tenant_id";

    /// <summary>Session setting that is <c>on</c> for the explicit, audited cross-tenant mode.</summary>
    public const string UnscopedSetting = "app.unscoped";

    public const string PolicyName = "flowledger_tenant_isolation";

    /// <summary>
    /// The policy predicate for one tenant column. <c>nullif(..., '')</c> matters: after a <c>RESET</c> Postgres returns an empty
    /// string (not NULL) for a custom setting, and <c>''::uuid</c> would raise instead of matching nothing. No tenant set means
    /// the comparison is NULL, so zero rows are visible and no row can be written.
    /// </summary>
    public static string Predicate(string tenantColumn) =>
        $"({TenantDataCatalog.Quote(tenantColumn)} = nullif(current_setting('{TenantSetting}', true), '')::uuid "
        + $"OR current_setting('{UnscopedSetting}', true) = 'on')";

    /// <summary>The tenant-owned tables the policies cover, ordered by name.</summary>
    public static IReadOnlyList<TenantTable> Tables(IModel model) => TenantDataCatalog.FromModel(model);

    /// <summary>Idempotent enable + force + policy for every tenant-owned table.</summary>
    public static string Generate(IModel model)
    {
        var sb = new StringBuilder();
        sb.Append("-- GENERATED from the EF model by RowLevelSecuritySql (ADR 0023 P3). Do not edit by hand.\n");
        sb.Append("-- Regenerate: FLOWLEDGER_REGENERATE_RLS=1 dotnet test tests/FlowLedger.Infrastructure.Tests --filter RowLevelSecurityArchitectureTests\n");
        sb.Append("-- Idempotent: safe to re-run after every migration. Needs the table owner (the migration role).\n");
        foreach (var t in Tables(model))
        {
            var table = TenantDataCatalog.QualifiedName(t);
            var predicate = Predicate(t.TenantColumn);
            sb.Append('\n');
            sb.Append(CultureInfo.InvariantCulture, $"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;\n");
            sb.Append(CultureInfo.InvariantCulture, $"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;\n");
            sb.Append(CultureInfo.InvariantCulture, $"DROP POLICY IF EXISTS {PolicyName} ON {table};\n");
            sb.Append(CultureInfo.InvariantCulture, $"CREATE POLICY {PolicyName} ON {table} AS PERMISSIVE FOR ALL USING {predicate} WITH CHECK {predicate};\n");
        }

        return sb.ToString();
    }

    /// <summary>The inverse: removes the policies and turns RLS off. Run before switching the flag off or rolling back.</summary>
    public static string GenerateRollback(IModel model)
    {
        var sb = new StringBuilder();
        sb.Append("-- GENERATED from the EF model by RowLevelSecuritySql (ADR 0023 P3): disables row-level security. Do not edit by hand.\n");
        sb.Append("-- Regenerate: FLOWLEDGER_REGENERATE_RLS=1 dotnet test tests/FlowLedger.Infrastructure.Tests --filter RowLevelSecurityArchitectureTests\n");
        sb.Append("-- Operator rollback: run as the table owner (the migration role) BEFORE setting TenantProtection:RowLevelSecurity=false. Idempotent.\n");
        foreach (var t in Tables(model))
        {
            var table = TenantDataCatalog.QualifiedName(t);
            sb.Append('\n');
            sb.Append(CultureInfo.InvariantCulture, $"DROP POLICY IF EXISTS {PolicyName} ON {table};\n");
            sb.Append(CultureInfo.InvariantCulture, $"ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY;\n");
            sb.Append(CultureInfo.InvariantCulture, $"ALTER TABLE {table} DISABLE ROW LEVEL SECURITY;\n");
        }

        return sb.ToString();
    }
}
