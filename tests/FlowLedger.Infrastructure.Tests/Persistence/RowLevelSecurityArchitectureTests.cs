using System.Text.RegularExpressions;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Rls;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// ADR 0023 P3 build gate (no database needed): every tenant-owned entity has an EF query filter AND a row-level-security policy in
/// the checked-in generated artifact, and that artifact is exactly what the generator emits from the current model. A new tenant
/// entity without a filter, or a model change without regenerating, fails the build.
/// </summary>
public sealed class RowLevelSecurityArchitectureTests
{
    private static FlowLedgerDbContext Context() =>
        new(new DbContextOptionsBuilder<FlowLedgerDbContext>()
                .UseNpgsql("Host=localhost;Database=never_connected;Username=x;Password=x")
                .Options,
            new NoOpDomainEventDispatcher(),
            TestTenantContext.New());

    private static string ArtifactPath(string fileName = "tenant-rls.generated.sql")
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FlowLedger.slnx")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull();
        return Path.Combine(dir!.FullName, "src", "FlowLedger.Infrastructure", "Persistence", "Rls", fileName);
    }

    [Fact]
    public void Checked_in_artifact_is_exactly_what_the_generator_emits_from_the_model()
    {
        using var ctx = Context();
        var generated = RowLevelSecuritySql.Generate(ctx.Model);

        // Regenerate on purpose: FLOWLEDGER_REGENERATE_RLS=1 dotnet test ... --filter RowLevelSecurityArchitectureTests
        if (Environment.GetEnvironmentVariable("FLOWLEDGER_REGENERATE_RLS") == "1")
        {
            File.WriteAllText(ArtifactPath(), generated);
        }

        File.Exists(ArtifactPath()).Should().BeTrue("the generated RLS artifact must be checked in");
        File.ReadAllText(ArtifactPath()).Should().Be(generated,
            "the model changed: regenerate with FLOWLEDGER_REGENERATE_RLS=1 (see the header of tenant-rls.generated.sql)");
        generated.Should().NotContain("\r", "generated SQL uses LF endings so the CI format check passes");
    }

    [Fact]
    public void Checked_in_rollback_artifact_is_exactly_what_the_generator_emits_from_the_model()
    {
        using var ctx = Context();
        var generated = RowLevelSecuritySql.GenerateRollback(ctx.Model);
        var path = ArtifactPath("tenant-rls.rollback.generated.sql");

        if (Environment.GetEnvironmentVariable("FLOWLEDGER_REGENERATE_RLS") == "1")
        {
            File.WriteAllText(path, generated);
        }

        File.Exists(path).Should().BeTrue("the generated RLS rollback artifact must be checked in so operators can run it without writing SQL");
        File.ReadAllText(path).Should().Be(generated,
            "the model changed: regenerate with FLOWLEDGER_REGENERATE_RLS=1 (see the header of tenant-rls.rollback.generated.sql)");
        generated.Should().NotContain("\r", "generated SQL uses LF endings so the CI format check passes");
    }

    [Fact]
    public void Generation_is_deterministic()
    {
        using var a = Context();
        using var b = Context();
        RowLevelSecuritySql.Generate(a.Model).Should().Be(RowLevelSecuritySql.Generate(b.Model));
    }

    [Fact]
    public void Every_tenant_owned_entity_has_a_query_filter_and_an_RLS_policy_in_the_artifact()
    {
        using var ctx = Context();
        var artifact = File.ReadAllText(ArtifactPath());
        var tenantOwned = ctx.Model.GetEntityTypes()
            .Where(e => !e.IsOwned() && e.BaseType is null && e.FindProperty("TenantId") is not null && e.GetTableName() is not null)
            .ToList();
        tenantOwned.Count.Should().BeGreaterThanOrEqualTo(25, "the guard must actually find the tenant-owned entities, or it proves nothing");

        var missingFilter = tenantOwned.Where(e => !e.GetDeclaredQueryFilters().Any()).Select(e => e.ClrType.Name).ToList();
        missingFilter.Should().BeEmpty("a tenant-owned entity needs an EF query filter as well as an RLS policy");

        var missingPolicy = new List<string>();
        foreach (var e in tenantOwned)
        {
            var table = $"\"{e.GetSchema() ?? "public"}\".\"{e.GetTableName()}\"";
            var covered = artifact.Contains($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;", StringComparison.Ordinal)
                && artifact.Contains($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal)
                && artifact.Contains($"CREATE POLICY {RowLevelSecuritySql.PolicyName} ON {table} ", StringComparison.Ordinal);
            if (!covered)
            {
                missingPolicy.Add(e.ClrType.Name);
            }
        }

        missingPolicy.Should().BeEmpty("a tenant-owned entity without an enabled, forced RLS policy leaks if the application filter is ever bypassed");
    }

    [Fact]
    public void The_artifact_covers_only_tenant_owned_tables_never_host_wide_ones()
    {
        var artifact = File.ReadAllText(ArtifactPath());
        var covered = Regex.Matches(artifact, "CREATE POLICY \\w+ ON \"public\".\"(?<t>\\w+)\"").Select(m => m.Groups["t"].Value).ToList();
        covered.Should().NotBeEmpty();
        covered.Should().OnlyHaveUniqueItems();
        covered.Where(HostWideEntities.Tables.ContainsKey).Should().BeEmpty(
            "host-wide tables (HostWideEntities) have no tenant to isolate by and are reached through HostDb, which sets no tenant");

        using var ctx = Context();
        covered.Should().BeEquivalentTo(RowLevelSecuritySql.Tables(ctx.Model).Select(t => t.Table));
    }

    [Fact]
    public void The_policy_fails_closed_when_no_tenant_is_set()
    {
        // '' (what Postgres returns for an unset custom setting after RESET) must become NULL, never a uuid cast error.
        var predicate = RowLevelSecuritySql.Predicate("tenant_id");
        predicate.Should().Contain("nullif(current_setting('app.tenant_id', true), '')::uuid");
        predicate.Should().Contain("current_setting('app.unscoped', true) = 'on'");
    }

    [Fact]
    public void Rollback_script_removes_every_policy_the_artifact_creates()
    {
        using var ctx = Context();
        var rollback = RowLevelSecuritySql.GenerateRollback(ctx.Model);
        foreach (var t in RowLevelSecuritySql.Tables(ctx.Model))
        {
            rollback.Should().Contain($"DROP POLICY IF EXISTS {RowLevelSecuritySql.PolicyName} ON \"public\".\"{t.Table}\";");
            rollback.Should().Contain($"ALTER TABLE \"public\".\"{t.Table}\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
