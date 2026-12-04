using System.Security.Cryptography;
using FlowLedger.Application.Features.Users;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Health;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FlowLedger.Infrastructure.Tests.Sharding;

/// <summary>A tenant context a test can switch, standing in for the request or job scope.</summary>
internal sealed class SwitchableTenant : ITenantContext
{
    public Guid TenantId { get; set; }

    public Guid UserId => TenantId;
}

/// <summary>
/// ADR 0023 P5 against two REAL Postgres servers: container one holds the primary shard ("shard1") and the tenant directory (a database of
/// its own), container two holds shard "two" under a different role. The whole stack is wired through <c>AddInfrastructure</c> so the
/// routing under test is the production routing.
/// </summary>
public sealed class ShardingFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _one = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_primary").WithUsername("primary_user").WithPassword("primary_password_local").Build();

    private readonly PostgreSqlContainer _two = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_two").WithUsername("shard_two_user").WithPassword("shard_two_password_local").Build();

    internal ServiceProvider Services { get; private set; } = null!;

    internal IConfiguration Configuration { get; private set; } = null!;

    public string PrimaryConnection => _one.GetConnectionString();

    public string TwoConnection => _two.GetConnectionString();

    public string DirectoryConnection { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_one.StartAsync(), _two.StartAsync());
        await using (var admin = new NpgsqlConnection(PrimaryConnection))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand("CREATE DATABASE flowledger_directory", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        DirectoryConnection = new NpgsqlConnectionStringBuilder(PrimaryConnection) { Database = "flowledger_directory" }.ConnectionString;
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = PrimaryConnection,
            ["ConnectionStrings:flowledger-shard-two"] = TwoConnection,
            ["ConnectionStrings:directory"] = DirectoryConnection,
            ["TenantProtection:Directory"] = "true",
            ["TenantProtection:DirectoryKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["TenantProtection:Sharding"] = "true",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration);
        services.AddScoped<SwitchableTenant>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<SwitchableTenant>());
        services.AddInfrastructure(Configuration);
        Services = services.BuildServiceProvider();

        // The same two steps `--migrate` runs: every shard, then the directory.
        await new DatabaseMigrationService(Services, NullLogger<DatabaseMigrationService>.Instance, Configuration).StartAsync(CancellationToken.None);
        await new DirectoryMigrationHostedService(Services).StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await Task.WhenAll(_one.DisposeAsync().AsTask(), _two.DisposeAsync().AsTask());
    }

    /// <summary>Registers a tenant in the directory with its shard assignment (and in the primary's user table, so fan-out lists it).</summary>
    internal async Task AssignAsync(Guid ledgerTenant, string shard, bool asLogin = true)
    {
        var directory = Services.GetRequiredService<DirectoryDb>();
        await using (var db = directory.Create())
        {
            var tenantRef = new Guid(RandomNumberGenerator.GetBytes(16));
            db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = ledgerTenant, Status = "active", CreatedUtc = TestClock.Provider.GetUtcNow() });
            db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = shard, AssignedUtc = TestClock.Provider.GetUtcNow() });
            await db.SaveChangesAsync();
        }

        if (asLogin)
        {
            await using var host = Services.GetRequiredService<HostDb>().Create();
            host.AppUsers.Add(AppUserRecord.Create(Guid.NewGuid(), "test", "sub-" + ledgerTenant, null, null, ledgerTenant, false, FlowLedger.Application.Features.Users.TenantRole.Owner));
            await host.SaveChangesAsync();
        }

        Services.GetRequiredService<ITenantShardResolver>().InvalidateAll();
    }

    internal AsyncServiceScope ScopeFor(Guid tenant)
    {
        var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = tenant;
        return scope;
    }

    public static async Task<long> CountAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static Account NewAccount(Guid tenant, string name) =>
        Account.Create(TenantId.From(tenant), name, AccountType.Checking, new Money(1m, Currency.Usd), TestClock.Provider);

    internal async Task SeedAsync(Guid tenant, params string[] names)
    {
        await using var scope = ScopeFor(tenant);
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        foreach (var name in names)
        {
            db.Accounts.Add(NewAccount(tenant, name));
        }

        await db.SaveChangesAsync();
    }
}

public sealed class ShardingIntegrationTests(ShardingFixture fx) : IClassFixture<ShardingFixture>
{
    [DockerFact]
    public async Task Migrations_are_applied_to_every_shard_and_neither_has_pending_ones()
    {
        var shards = fx.Services.GetRequiredService<LedgerShards>();
        shards.Names.Should().Equal("primary", "two");

        foreach (var shard in shards.Names)
        {
            await using var db = shards.HostFor(shard).Create();
            (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty($"shard {shard} must be fully migrated");
            (await db.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
        }
    }

    [DockerFact]
    public async Task A_tenant_lives_only_on_its_shard_and_cannot_read_the_other()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");

        await fx.SeedAsync(a, "a-checking", "a-savings");
        await fx.SeedAsync(b, "b-checking");

        // Physically: A's rows only in shard one, B's only in shard two.
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{a}'")).Should().Be(2);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(1);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{a}'")).Should().Be(0);

        // Through the app: each sees only its own, even with every query filter ignored (the other tenant's rows are not in the database it talks to).
        await using (var scope = fx.ScopeFor(a))
        {
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            (await db.Accounts.IgnoreQueryFilters().Select(x => x.Name).ToListAsync()).Should().Contain(["a-checking", "a-savings"]).And.NotContain("b-checking");
        }

        await using (var scope = fx.ScopeFor(b))
        {
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            (await db.Accounts.IgnoreQueryFilters().Select(x => x.Name).ToListAsync()).Should().Contain("b-checking").And.NotContain(["a-checking", "a-savings"]);
        }
    }

    [DockerFact]
    public async Task Contexts_alternating_between_shards_keep_routing_correctly()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");

        for (var i = 0; i < 30; i++)
        {
            var tenant = i % 2 == 0 ? a : b;
            await fx.SeedAsync(tenant, $"alt-{i}");
        }

        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{a}'")).Should().Be(15);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(15);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{a}'")).Should().Be(0);
    }

    [DockerFact]
    public async Task Request_contexts_share_EF_internal_services_per_shard_instead_of_rebuilding_them_per_scope()
    {
        // EF builds a new internal service provider for every distinct interceptor/options set: a per-context interceptor would make
        // every request expensive (and trips EF's "many service providers" guard). The routing guard is one shared instance.
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");

        var modelSources = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < 12; i++)
        {
            await using var scope = fx.ScopeFor(i % 2 == 0 ? a : b);
            modelSources.Add(((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>()).Instance.GetRequiredService<Microsoft.EntityFrameworkCore.Infrastructure.IModelSource>());
        }

        modelSources.Count.Should().BeLessThanOrEqualTo(2, "at most one internal provider per shard, never one per scope");
    }

    [DockerFact]
    public async Task A_tenant_with_no_shard_row_defaults_to_primary()
    {
        var unassigned = Guid.NewGuid();
        await fx.SeedAsync(unassigned, "default-home");

        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{unassigned}'")).Should().Be(1);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{unassigned}'")).Should().Be(0);
    }

    [DockerFact]
    public async Task A_shard_name_without_a_connection_string_fails_closed_instead_of_using_primary()
    {
        var lost = Guid.NewGuid();
        await fx.AssignAsync(lost, "ghost");

        await using var scope = fx.ScopeFor(lost);
        var act = () => scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        act.Should().Throw<UnknownShardException>().WithMessage("*ghost*");
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{lost}'")).Should().Be(0);
    }

    [DockerFact]
    public async Task A_context_pinned_to_one_shard_refuses_to_connect_after_its_tenant_moves()
    {
        var mover = Guid.NewGuid();
        await fx.AssignAsync(mover, "primary");

        await using var scope = fx.ScopeFor(mover);
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>(); // built for "primary"
        await using (var dir = fx.Services.GetRequiredService<DirectoryDb>().Create())
        {
            await dir.Database.ExecuteSqlRawAsync("UPDATE directory.shards SET shard_name = 'two' WHERE tenant_ref IN (SELECT tenant_ref FROM directory.tenants WHERE legacy_tenant_id = {0})", mover);
        }

        fx.Services.GetRequiredService<ITenantShardResolver>().InvalidateAll();

        var act = async () => await db.Accounts.CountAsync();
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*wrong shard*");
    }

    [DockerFact]
    public async Task Fan_out_over_the_tenant_list_reaches_the_rows_on_both_shards()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");
        await fx.SeedAsync(a, "fan-a");
        await fx.SeedAsync(b, "fan-b");

        var directory = fx.Services.GetRequiredService<IUserDirectory>();
        var tenants = await directory.ListTenantIdsAsync();
        tenants.Should().Contain([a, b]);

        // What TenantFanOut does: one DI scope per tenant with that tenant active; the scoped context lands on the tenant's shard.
        var seen = new Dictionary<Guid, List<string>>();
        foreach (var tenant in tenants.Where(t => t == a || t == b))
        {
            await using var scope = fx.ScopeFor(tenant);
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            seen[tenant] = await db.Accounts.Select(x => x.Name).ToListAsync();
        }

        seen[a].Should().Equal("fan-a");
        seen[b].Should().Equal("fan-b");
    }

    [DockerFact]
    public async Task Readiness_is_unhealthy_when_any_shard_lags_and_names_it()
    {
        var shards = fx.Services.GetRequiredService<LedgerShards>();
        var check = new PostgresReadinessCheck(fx.Configuration, shards);
        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);

        string? migrationId;
        await using (var conn = new NpgsqlConnection(fx.TwoConnection))
        {
            await conn.OpenAsync();
            await using var pick = new NpgsqlCommand("SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY 1 DESC LIMIT 1", conn);
            migrationId = (string?)await pick.ExecuteScalarAsync();
            await using var del = new NpgsqlCommand("DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @m", conn);
            del.Parameters.AddWithValue("m", migrationId!);
            await del.ExecuteNonQueryAsync();
        }

        try
        {
            var result = await check.CheckHealthAsync(new HealthCheckContext());
            result.Status.Should().Be(HealthStatus.Unhealthy);
            result.Description.Should().Contain("shard 'two'").And.Contain("pending migration");
        }
        finally
        {
            await using var conn = new NpgsqlConnection(fx.TwoConnection);
            await conn.OpenAsync();
            await using var restore = new NpgsqlCommand("INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES (@m, '10.0.0')", conn);
            restore.Parameters.AddWithValue("m", migrationId!);
            await restore.ExecuteNonQueryAsync();
        }

        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
    }

    [DockerFact]
    public async Task Erasing_a_tenant_on_the_other_shard_works_while_running_as_a_different_tenant()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");
        await fx.SeedAsync(a, "keep-me");
        await fx.SeedAsync(b, "erase-me-1", "erase-me-2");

        await using (var scope = fx.ScopeFor(a)) // the caller is tenant A (the household-admin path); the target is B on shard two
        {
            var erasure = scope.ServiceProvider.GetRequiredService<ITenantErasure>();
            var result = await erasure.EraseAsync(b);
            result.RowsDeleted["accounts"].Should().Be(2);
        }

        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{a}'")).Should().Be(1);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{b}' AND status = 'deleted'")).Should().Be(1, "the registry is host-wide and lives on primary");
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM app_users WHERE tenant_id = '{b}'")).Should().Be(0, "the login rows on primary are erased too");
    }

    [DockerFact]
    public async Task The_webhook_owner_lookup_searches_every_shard()
    {
        var b = Guid.NewGuid();
        await fx.AssignAsync(b, "two", asLogin: false);
        var member = "member-" + Guid.NewGuid().ToString("N");
        await using (var scope = fx.ScopeFor(b))
        {
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO provider_connections (id, tenant_id, provider_name, member_provider_id, institution, status, created_at, updated_at) VALUES ({Guid.NewGuid()}, {b}, 'mx', {member}, 'bank', 'active', now(), now())");
        }

        await using var resolverScope = fx.Services.CreateAsyncScope();
        var resolver = resolverScope.ServiceProvider.GetRequiredService<FlowLedger.Application.Abstractions.IWebhookTenantResolver>();
        (await resolver.ResolveAsync(new ConnectorId("mx"), member)).Should().Be(b);
    }

    [DockerFact]
    public async Task A_backup_cycle_snapshots_and_drills_every_shard()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "primary");
        await fx.AssignAsync(b, "two");
        await fx.SeedAsync(a, "bk-a");
        await fx.SeedAsync(b, "bk-b");

        var root = Path.Combine(Path.GetTempPath(), "fl-shard-bk-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runner = fx.Services.GetRequiredService<BackupRunner>();
            runner.ExtraShards.Select(s => s.Name).Should().Equal("two");

            var settings = new BackupSettings(root, null, null, null, "restic", 30, true);
            var shards = fx.Services.GetRequiredService<LedgerShards>();
            var configured = new BackupRunner(shards.PrimaryConnectionString, settings, new BackupRunStore(shards.PrimaryConnectionString), NullLogger.Instance)
            {
                ExtraShards = runner.ExtraShards,
            };
            var result = await KeyLifecycleFixture.RunBackupAsync(configured);

            result.Ok.Should().BeTrue(result.Error);
            result.DrillOk.Should().BeTrue();
            Directory.GetDirectories(root, "backup-*").Should().ContainSingle();
            var shardSnapshot = Directory.GetDirectories(Path.Combine(root, "shard-two"), "backup-*").Should().ContainSingle().Subject;
            (await DatabaseSnapshotService.VerifyAsync(shardSnapshot)).Ok.Should().BeTrue();
            (await File.ReadAllTextAsync(Path.Combine(shardSnapshot, "accounts.csv"))).Should().Contain("bk-b").And.NotContain("bk-a");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [DockerFact]
    public async Task Retention_prunes_every_shard()
    {
        // Old link codes on BOTH databases: the registered retention job (one connection per shard) removes them all.
        var code = "old-" + Guid.NewGuid().ToString("N");
        foreach (var connection in new[] { fx.PrimaryConnection, fx.TwoConnection })
        {
            await ShardingFixture.CountAsync(connection,
                $"WITH i AS (INSERT INTO app_user_link_codes (code_hash, tenant_id, expires_utc) VALUES ('{code}', '{Guid.NewGuid()}', now() - interval '30 days') RETURNING 1) SELECT count(*) FROM i");
        }

        var result = await fx.Services.GetRequiredService<DataRetention>().PruneAsync();

        result.LinkCodesDeleted.Should().BeGreaterThanOrEqualTo(2);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM app_user_link_codes WHERE code_hash = '{code}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM app_user_link_codes WHERE code_hash = '{code}'")).Should().Be(0);
    }

    [DockerFact]
    public async Task A_sharded_tenants_export_merges_its_shard_with_the_host_wide_rows_and_never_leaks_another_tenant()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await fx.AssignAsync(a, "two");
        await fx.AssignAsync(b, "two");
        await fx.SeedAsync(a, "export-a-checking");
        await fx.SeedAsync(b, "export-b-checking");

        var root = Path.Combine(Path.GetTempPath(), "fl-shard-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            var archive = new FlowLedger.Infrastructure.DataSafety.DataArchive(
                fx.Configuration,
                FlowLedger.Infrastructure.DataSafety.BackupSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Directory"] = root }).Build()),
                null,
                fx.Services.GetRequiredService<LedgerShards>(),
                fx.Services.GetRequiredService<ITenantShardResolver>());

            var zip = await archive.ExportAsync(a);

            using var bundle = System.IO.Compression.ZipFile.OpenRead(zip);
            string Read(string name) => new StreamReader(bundle.GetEntry(name)!.Open()).ReadToEnd();
            Read("accounts.csv").Should().Contain("export-a-checking").And.NotContain("export-b-checking");
            Read("app_users.csv").Should().Contain("sub-" + a).And.NotContain(b.ToString(), "the login row lives on primary and is merged in");
            var manifest = System.Text.Json.JsonSerializer.Deserialize<FlowLedger.Infrastructure.DataSafety.SnapshotManifest>(Read("manifest.json"))!;
            manifest.TenantId.Should().Be(a);
            manifest.Tables.Single(t => t.Table == "accounts").Rows.Should().Be(1);
            manifest.Tables.Single(t => t.Table == "app_users").Rows.Should().Be(1);

            var all = async () => await archive.ExportAsync(null);
            await all.Should().ThrowAsync<NotSupportedException>("the whole-database dump stays refused on a sharded install");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
