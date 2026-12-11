using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Rls;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// ADR 0023 P3, against a real Postgres: the generated policies are applied to the fully migrated schema and the application then
/// connects as a plain role (no superuser, no BYPASSRLS), the way a hardened runtime would. Proves that with row-level security on,
/// no tenant means no rows, a tenant cannot read or write another tenant's rows even with every EF filter ignored, the explicit
/// unscoped mode and the per-tenant fan-out still work, and a pooled connection never carries a tenant to its next lease.
/// </summary>
public sealed class RowLevelSecurityFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_rls")
        .WithUsername("owner")
        .WithPassword("owner_password_local")
        .Build();

    private static readonly TenantRlsConnectionInterceptor Interceptor = new();

    /// <summary>Superuser: seeds data and inspects (it bypasses RLS, like the migration role would).</summary>
    public string AdminConnectionString => _container.GetConnectionString();

    /// <summary>The runtime role: NOSUPERUSER NOBYPASSRLS, DML only.</summary>
    public string AppConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using var admin = new FlowLedgerDbContext(
            new DbContextOptionsBuilder<FlowLedgerDbContext>()
                .UseNpgsql(AdminConnectionString, n => n.MigrationsAssembly(typeof(FlowLedgerDbContext).Assembly.GetName().Name)).Options,
            new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
        await admin.Database.MigrateAsync();
        await admin.Database.ExecuteSqlRawAsync(RowLevelSecuritySql.Generate(admin.Model));
        // Re-running must be harmless (idempotent): the migration service applies it after every migrate.
        await admin.Database.ExecuteSqlRawAsync(RowLevelSecuritySql.Generate(admin.Model));

        await admin.Database.ExecuteSqlRawAsync("""
            CREATE ROLE flowledger_app LOGIN PASSWORD 'app_password_local' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
            GRANT USAGE ON SCHEMA public TO flowledger_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO flowledger_app;
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO flowledger_app;
            """);

        AppConnectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Username = "flowledger_app",
            Password = "app_password_local",
        }.ConnectionString;
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>A context as the hardened runtime builds it: runtime role plus the tenant interceptor.</summary>
    public FlowLedgerDbContext App(ITenantContext tenant) => new(
        new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(AppConnectionString).AddInterceptors(Interceptor).Options,
        new NoOpDomainEventDispatcher(), tenant);

    /// <summary>The same, in the explicit unscoped mode.</summary>
    public FlowLedgerDbContext AppUnscoped() => App(UnscopedTenantContext.Instance);

    /// <summary>The runtime role with NO interceptor: a context that never told Postgres who it is.</summary>
    public FlowLedgerDbContext AppWithoutInterceptor(ITenantContext tenant) => new(
        new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(AppConnectionString).Options,
        new NoOpDomainEventDispatcher(), tenant);

    public async Task<long> CountAsAdminAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static Account NewAccount(Guid tenant, string name) =>
        Account.Create(TenantId.From(tenant), name, AccountType.Checking, new Money(1m, Currency.Usd), TestClock.Provider);
}

public sealed class RowLevelSecurityIntegrationTests(RowLevelSecurityFixture fx) : IClassFixture<RowLevelSecurityFixture>
{
    private static async Task SeedAsync(RowLevelSecurityFixture fx, Guid tenant, params string[] names)
    {
        await using var db = fx.App(new TestTenantContext(tenant));
        foreach (var n in names)
        {
            db.Accounts.Add(RowLevelSecurityFixture.NewAccount(tenant, n));
        }

        await db.SaveChangesAsync();
    }

    private sealed class NoRefusals : FlowLedger.Application.Features.Users.ITenantErasure
    {
        public string? RefusalFor(Guid tenantId) => null;

        public Task<FlowLedger.Application.Features.Users.TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// The duplicate-tenant detection runs inside the API process (#338) as the plain runtime role: a HostDb context carries no RLS interceptor, so the source must scope its
    /// own reads. Without that the data counts read 0 for every tenant and the operator would choose the household from a list that shows nothing.
    /// </summary>
    [DockerFact]
    public async Task Duplicate_tenant_detection_sees_every_tenants_data_as_the_runtime_role()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await SeedAsync(fx, a, "one", "two");
        await SeedAsync(fx, b, "three");
        await using (var conn = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO tenants (id, status, created_utc) VALUES (@a, 'active', now()), (@b, 'active', now()) ON CONFLICT DO NOTHING", conn);
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            await cmd.ExecuteNonQueryAsync();
        }

        var source = new FlowLedger.Infrastructure.DataSafety.PostgresDuplicateTenantSource(new HostDb(fx.AppConnectionString), new NoRefusals());

        var profiles = await source.ProfilesAsync(default);

        profiles.Single(p => p.Id == a).Accounts.Should().Be(2);
        profiles.Single(p => p.Id == b).Accounts.Should().Be(1);
        await source.ContentAsync(default);
    }

    [DockerFact]
    public async Task Policies_are_enabled_and_forced_on_every_tenant_table()
    {
        await using var admin = new FlowLedgerDbContext(
            new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql(fx.AdminConnectionString).Options,
            new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
        var expected = RowLevelSecuritySql.Tables(admin.Model).Select(t => t.Table).Order(StringComparer.Ordinal).ToList();

        var forced = await admin.Database.SqlQueryRaw<string>(
            "SELECT c.relname AS \"Value\" FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = 'public' AND c.relrowsecurity AND c.relforcerowsecurity ORDER BY c.relname").ToListAsync();
        var withPolicy = await admin.Database.SqlQueryRaw<string>(
            "SELECT tablename AS \"Value\" FROM pg_policies WHERE schemaname = 'public' AND policyname = 'flowledger_tenant_isolation' ORDER BY tablename").ToListAsync();

        forced.Should().Equal(expected);
        withPolicy.Should().Equal(expected);
    }

    [DockerFact]
    public async Task No_tenant_set_returns_zero_rows_and_blocks_writes()
    {
        var a = Guid.NewGuid();
        await SeedAsync(fx, a, "visible-to-a");
        (await fx.CountAsAdminAsync("SELECT count(*) FROM accounts WHERE name = 'visible-to-a'")).Should().Be(1);

        // A raw connection that never set app.tenant_id (the runtime role, plain SQL).
        await using (var conn = new NpgsqlConnection(fx.AppConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM accounts", conn);
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(0);
        }

        // An EF context that skipped the interceptor, with every EF filter ignored, sees nothing and cannot write.
        await using var blind = fx.AppWithoutInterceptor(new TestTenantContext(a));
        (await blind.Accounts.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        blind.Accounts.Add(RowLevelSecurityFixture.NewAccount(a, "written-blind"));
        var write = async () => await blind.SaveChangesAsync();
        (await write.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("42501");

        // A scoped context whose tenant is the empty id (unauthenticated) is the same: no tenant, no rows.
        await using var nobody = fx.App(new TestTenantContext(Guid.Empty));
        (await nobody.Accounts.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [DockerFact]
    public async Task Tenant_A_cannot_read_or_write_tenant_B_even_with_IgnoreQueryFilters()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await SeedAsync(fx, a, "a-only");
        await SeedAsync(fx, b, "b-only");

        await using var asA = fx.App(new TestTenantContext(a));

        // Read: the EF filter is gone, Postgres still hides B.
        var seen = await asA.Accounts.IgnoreQueryFilters().Select(x => x.Name).ToListAsync();
        seen.Should().Contain("a-only").And.NotContain("b-only");
        (await asA.Accounts.IgnoreQueryFilters().CountAsync(x => x.Name == "b-only")).Should().Be(0);

        // Write: updating or deleting B's row touches nothing.
        (await asA.Accounts.IgnoreQueryFilters().Where(x => x.Name == "b-only").ExecuteDeleteAsync()).Should().Be(0);
        (await asA.Accounts.IgnoreQueryFilters().Where(x => x.Name == "b-only").ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, "hijacked"))).Should().Be(0);

        // Write: moving a row into tenant B (the application's own tenant guard is bypassed by raw SQL) is rejected by WITH CHECK.
        var plant = async () => await asA.Database.ExecuteSqlInterpolatedAsync($"UPDATE accounts SET tenant_id = {b} WHERE name = 'a-only'");
        (await plant.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");

        (await fx.CountAsAdminAsync("SELECT count(*) FROM accounts WHERE name = 'b-only'")).Should().Be(1, "B's row is untouched");
        (await fx.CountAsAdminAsync("SELECT count(*) FROM accounts WHERE name = 'hijacked'")).Should().Be(0);
        (await fx.CountAsAdminAsync($"SELECT count(*) FROM accounts WHERE name = 'a-only' AND tenant_id = '{a}'")).Should().Be(1, "A's row did not move");
    }

    [DockerFact]
    public async Task Unscoped_mode_sees_every_tenant_and_per_tenant_fan_out_stays_isolated()
    {
        var tenants = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < tenants.Count; i++)
        {
            await SeedAsync(fx, tenants[i], Enumerable.Range(0, i + 1).Select(n => $"fan-{tenants[i]:N}-{n}").ToArray());
        }

        // Explicit unscoped mode (admin, webhook resolver, restore drill): all tenants, and it may write for any tenant.
        await using (var unscoped = fx.AppUnscoped())
        {
            var all = await unscoped.Accounts.Where(x => x.Name.StartsWith("fan-")).Select(x => x.Name).ToListAsync();
            all.Should().HaveCount(1 + 2 + 3);
            unscoped.Accounts.Add(RowLevelSecurityFixture.NewAccount(tenants[0], $"fan-{tenants[0]:N}-unscoped-write"));
            await unscoped.SaveChangesAsync();
        }

        // Fan-out (Worker jobs): the tenant list comes from the host-wide side, then one scoped context per tenant, each isolated.
        for (var i = 0; i < tenants.Count; i++)
        {
            await using var scoped = fx.App(new TestTenantContext(tenants[i]));
            var names = await scoped.Accounts.IgnoreQueryFilters().Where(x => x.Name.StartsWith("fan-")).Select(x => x.Name).ToListAsync();
            names.Should().OnlyContain(n => n.StartsWith($"fan-{tenants[i]:N}-", StringComparison.Ordinal));
            names.Should().HaveCount(i + 1 + (i == 0 ? 1 : 0));
        }
    }

    [DockerFact]
    public async Task A_pooled_connection_never_carries_the_previous_tenant_to_its_next_lease()
    {
        // One physical connection, so the second lease is guaranteed to be the one the first tenant used.
        var pooled = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { Pooling = true, MaxPoolSize = 1, MinPoolSize = 0 }.ConnectionString;
        var tenant = Guid.NewGuid();
        await SeedAsync(fx, tenant, "pooled-row");

        await using (var first = new NpgsqlConnection(pooled))
        {
            await first.OpenAsync();
            await RlsSession.ScopeAsync(first, tenant, CancellationToken.None);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM accounts WHERE name = 'pooled-row'", first);
            Convert.ToInt64(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(1);
        }

        await using (var second = new NpgsqlConnection(pooled))
        {
            await second.OpenAsync();
            await using (var setting = new NpgsqlCommand("SELECT coalesce(current_setting('app.tenant_id', true), '')", second))
            {
                (await setting.ExecuteScalarAsync()).Should().Be(string.Empty, "Npgsql resets the session when the connection returns to the pool");
            }

            await using var visible = new NpgsqlCommand("SELECT count(*) FROM accounts", second);
            Convert.ToInt64(await visible.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(0);
        }

        // The unscoped flag resets too.
        await using (var first = new NpgsqlConnection(pooled))
        {
            await first.OpenAsync();
            await RlsSession.UnscopeAsync(first, "test", CancellationToken.None);
        }

        await using var third = new NpgsqlConnection(pooled);
        await third.OpenAsync();
        await using var afterUnscoped = new NpgsqlCommand("SELECT count(*) FROM accounts", third);
        Convert.ToInt64(await afterUnscoped.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(0);
    }

    [DockerFact]
    public async Task Raw_whole_database_consumers_use_the_explicit_unscoped_connection()
    {
        await SeedAsync(fx, Guid.NewGuid(), "raw-1");
        await SeedAsync(fx, Guid.NewGuid(), "raw-2");

        await using var conn = await RlsSession.OpenUnscopedAsync(fx.AppConnectionString, "test", CancellationToken.None);
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM accounts WHERE name IN ('raw-1', 'raw-2')", conn);
        Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(2);
    }

    [DockerFact]
    public async Task Tenant_erasure_by_another_scope_still_deletes_exactly_the_erased_tenants_rows()
    {
        var caller = Guid.NewGuid();
        var erased = Guid.NewGuid();
        await SeedAsync(fx, caller, "caller-row");
        await SeedAsync(fx, erased, "erased-row-1", "erased-row-2");

        await using (var db = fx.App(new TestTenantContext(caller)))
        {
            var result = await new EfTenantErasure(db, Guid.NewGuid(), []).EraseAsync(erased);
            result.RowsDeleted.Should().ContainKey("accounts").WhoseValue.Should().Be(2);
        }

        (await fx.CountAsAdminAsync("SELECT count(*) FROM accounts WHERE name LIKE 'erased-row-%'")).Should().Be(0);
        (await fx.CountAsAdminAsync("SELECT count(*) FROM accounts WHERE name = 'caller-row'")).Should().Be(1);
    }
}
