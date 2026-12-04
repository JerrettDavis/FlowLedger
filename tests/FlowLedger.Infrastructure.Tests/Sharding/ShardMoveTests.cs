using System.Security.Cryptography;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FlowLedger.Infrastructure.Tests.Sharding;

/// <summary>
/// ADR 0023 P5 tenant move against two REAL Postgres servers (primary + directory on one, shard "two" on the other), column encryption and
/// row-level security ON, wired through <c>AddInfrastructure</c>. Contexts are created through <see cref="ShardedContexts"/> (one options object per shard)
/// so the many seeds and reads here do not each build an EF service provider.
/// </summary>
public sealed class ShardMoveFixture : IAsyncLifetime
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

    /// <summary>Plain runtime roles (no superuser, no BYPASSRLS), one per shard, the way a hardened deployment connects.</summary>
    public string AppOneConnection => new NpgsqlConnectionStringBuilder(PrimaryConnection) { Username = "move_app_one", Password = "move_one_pw_local" }.ConnectionString;

    public string AppTwoConnection => new NpgsqlConnectionStringBuilder(TwoConnection) { Username = "move_app_two", Password = "move_two_pw_local" }.ConnectionString;

    internal LedgerShards Shards => Services.GetRequiredService<LedgerShards>();

    internal ShardedContexts Contexts => Services.GetRequiredService<ShardedContexts>();

    internal ITenantShardResolver Resolver => Services.GetRequiredService<ITenantShardResolver>();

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
            ["TenantProtection:ShardCacheSeconds"] = "0", // no cached assignment to wait out: the fence is effective on the next lookup
            ["TenantProtection:ColumnEncryption"] = "true",
            ["TenantProtection:OwnedTextEncryption"] = "true", // issue #310: split notes are sealed too, and their ids are renumbered on a move
            ["TenantProtection:RowLevelSecurity"] = "true",
            ["TenantEncryption:Enabled"] = "true",
            ["TenantEncryption:Kek"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration);
        services.AddScoped<SwitchableTenant>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<SwitchableTenant>());
        services.AddInfrastructure(Configuration);
        Services = services.BuildServiceProvider();

        await new DatabaseMigrationService(Services, NullLogger<DatabaseMigrationService>.Instance, Configuration).StartAsync(CancellationToken.None);
        await new DirectoryMigrationHostedService(Services).StartAsync(CancellationToken.None);

        await GrantRuntimeRoleAsync(PrimaryConnection, "move_app_one", "move_one_pw_local");
        await GrantRuntimeRoleAsync(TwoConnection, "move_app_two", "move_two_pw_local");
    }

    private static async Task GrantRuntimeRoleAsync(string admin, string role, string password)
    {
        await using var conn = new NpgsqlConnection(admin);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO {role};
            """, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await Task.WhenAll(_one.DisposeAsync().AsTask(), _two.DisposeAsync().AsTask());
    }

    internal ShardMover Mover(LedgerShards? shards = null) => new(
        shards ?? Shards, Resolver, Services.GetRequiredService<DirectoryDb>(), Services.GetRequiredService<ILedgerTenantIdDeriver>(),
        Services.GetService<IAuditLog>(), TestClock.Provider, TimeSpan.Zero);

    /// <summary>A tenant registered in the directory on <paramref name="shard"/> with some data: three accounts (encrypted names), two transactions and a provider connection.</summary>
    internal async Task<Guid> SeedTenantAsync(string shard, string label, int accounts = 3)
    {
        var tenant = Guid.NewGuid();
        await using (var db = Services.GetRequiredService<DirectoryDb>().Create())
        {
            var tenantRef = new Guid(RandomNumberGenerator.GetBytes(16));
            db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = tenant, Status = "active", CreatedUtc = TestClock.Provider.GetUtcNow() });
            db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = shard, AssignedUtc = TestClock.Provider.GetUtcNow() });
            await db.SaveChangesAsync();
        }

        Resolver.InvalidateAll();
        await using var ctx = Contexts.ForTenant(tenant);
        var created = new List<Account>();
        for (var i = 0; i < accounts; i++)
        {
            var account = Account.Create(TenantId.From(tenant), $"{label}-account-{i}", AccountType.Checking, new Money(10m + i, Currency.Usd), TestClock.Provider);
            ctx.Accounts.Add(account);
            created.Add(account);
        }

        await ctx.SaveChangesAsync();
        foreach (var account in created.Take(2))
        {
            var transaction = Transaction.RecordActual(
                TenantId.From(tenant), account.AccountId, new Money(5m, Currency.Usd), TransactionDirection.Debit, $"{label}-coffee",
                new DateOnly(2026, 11, 1), null, TransactionSource.Manual, TestClock.Provider);
            transaction.SetSplits([new TransactionSplit(new Money(2m, Currency.Usd), null, $"{label}-a"), new TransactionSplit(new Money(3m, Currency.Usd), null, $"{label}-b")]);
            ctx.Transactions.Add(transaction);
        }

        await ctx.SaveChangesAsync();
        await ctx.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO provider_connections (id, tenant_id, provider_name, member_provider_id, institution, status, created_at, updated_at) VALUES ({Guid.NewGuid()}, {tenant}, 'mx', {"m-" + Guid.NewGuid():N}, 'bank', 'active', now(), now())");
        return tenant;
    }

    public static async Task<long> CountAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task<long> RowsOnAsync(string connection, Guid tenant) =>
        await CountAsync(connection, $"SELECT (SELECT count(*) FROM accounts WHERE tenant_id = '{tenant}') + (SELECT count(*) FROM transactions WHERE tenant_id = '{tenant}') + (SELECT count(*) FROM provider_connections WHERE tenant_id = '{tenant}')");

    public static async Task<List<string>> RawNamesAsync(string connection, Guid tenant)
    {
        var names = new List<string>();
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT name FROM accounts WHERE tenant_id = '{tenant}' ORDER BY id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<string> DirectoryShardAsync(Guid ledgerTenant)
    {
        await using var db = Services.GetRequiredService<DirectoryDb>().Create();
        var tenantRef = (await db.Tenants.AsNoTracking().FirstAsync(t => t.LegacyTenantId == ledgerTenant)).TenantRef;
        return (await db.Shards.AsNoTracking().FirstAsync(s => s.TenantRef == tenantRef)).ShardName;
    }

    public async Task<List<string>> PlainNamesAsync(Guid tenant)
    {
        await using var ctx = Contexts.ForTenant(tenant);
        return (await ctx.Accounts.AsNoTracking().ToListAsync()).Select(a => a.Name).Order(StringComparer.Ordinal).ToList();
    }
}

public sealed class ShardMoveTests(ShardMoveFixture fx) : IClassFixture<ShardMoveFixture>
{
    private static Guid RefOf(ShardMoveFixture fx, Guid ledger)
    {
        using var db = fx.Services.GetRequiredService<DirectoryDb>().Create();
        return db.Tenants.AsNoTracking().First(t => t.LegacyTenantId == ledger).TenantRef;
    }

    [DockerFact]
    public async Task A_move_copies_everything_verifies_flips_the_pointer_and_purges_the_source()
    {
        var a = await fx.SeedTenantAsync("primary", "mv");
        var bystander = await fx.SeedTenantAsync("primary", "stay");
        var ciphertext = await ShardMoveFixture.RawNamesAsync(fx.PrimaryConnection, a);
        ciphertext.Should().OnlyContain(n => n.StartsWith("e1:1:", StringComparison.Ordinal), "column encryption is on");
        var before = await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, a);
        before.Should().Be(3 + 2 + 1);

        var report = await fx.Mover().MoveAsync(RefOf(fx, a), "two", dryRun: false, TimeSpan.Zero, null, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.Moved, report.Detail);
        report.Rows["accounts"].Should().Be(3);
        report.EncryptedValuesVerified.Should().BeGreaterThan(0);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, a)).Should().Be(before);
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, a)).Should().Be(0, "the source is purged");
        (await fx.DirectoryShardAsync(a)).Should().Be("two");
        fx.Resolver.Resolve(a).Should().Be("two");

        // Ciphertext moved verbatim: same bytes, and it still opens (tenant id, table, column and row id are unchanged, so the AAD holds).
        (await ShardMoveFixture.RawNamesAsync(fx.TwoConnection, a)).Should().Equal(ciphertext);
        (await fx.PlainNamesAsync(a)).Should().Equal("mv-account-0", "mv-account-1", "mv-account-2");

        // Isolation after the move: the other tenant is untouched and nothing of either is on the wrong shard.
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, bystander)).Should().Be(6);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, bystander)).Should().Be(0);
        (await fx.PlainNamesAsync(bystander)).Should().Equal("stay-account-0", "stay-account-1", "stay-account-2");

        // The moved tenant now works through the normal request path (routed to shard two) and keeps writing there.
        await using (var scope = fx.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = a;
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            db.Accounts.Add(Account.Create(TenantId.From(a), "after-move", AccountType.Savings, new Money(1m, Currency.Usd), TestClock.Provider));
            await db.SaveChangesAsync();
        }

        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, a)).Should().Be(before + 1);
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, a)).Should().Be(0);
        (await ShardMoveFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action IN ('shard.move.fenced','shard.move.flipped','shard.move.complete')")).Should().BeGreaterThanOrEqualTo(3);
    }

    [DockerFact]
    public async Task Serial_child_keys_are_renumbered_on_the_target_so_they_cannot_collide_with_other_tenants()
    {
        // Each shard numbers transaction_splits 1, 2, 3, ... independently, so the moved tenant's split ids collide with the target's tenant's ids.
        var mover = await fx.SeedTenantAsync("primary", "splitmv");
        var resident = await fx.SeedTenantAsync("two", "splitres");
        (await ShardMoveFixture.CountAsync(fx.TwoConnection, "SELECT count(*) FROM transaction_splits")).Should().BeGreaterThanOrEqualTo(4);
        var ids = await ShardMoveFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = '{mover}'");
        ids.Should().Be(4);

        var report = await fx.Mover().MoveAsync(RefOf(fx, mover), "two", false, TimeSpan.Zero, null, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.Moved, report.Detail);
        report.Rows["transaction_splits"].Should().Be(4);
        (await ShardMoveFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = '{mover}'")).Should().Be(4);
        (await ShardMoveFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = '{resident}'")).Should().Be(4, "the resident tenant's splits are untouched");
        (await ShardMoveFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM transaction_splits s WHERE NOT EXISTS (SELECT 1 FROM transactions t WHERE t.id = s.transaction_id)")).Should().Be(0);
        (await ShardMoveFixture.CountAsync(fx.PrimaryConnection, $"SELECT count(*) FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = '{mover}'")).Should().Be(0, "child rows are purged with their parents");

        // Issue #310: the split notes are envelopes bound to (tenant, table, column, transaction id), not to the renumbered split id, so they still open on the target.
        (await ShardMoveFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM transaction_splits s JOIN transactions t ON t.id = s.transaction_id WHERE t.tenant_id = '{mover}' AND s.notes LIKE 'e1:%'")).Should().Be(4);
        await using var ctx = fx.Contexts.ForTenant(mover);
        var notes = (await ctx.Transactions.AsNoTracking().Include(t => t.Splits).ToListAsync()).SelectMany(t => t.Splits).Select(s => s.Notes).ToList();
        notes.Should().BeEquivalentTo(["splitmv-a", "splitmv-b", "splitmv-a", "splitmv-b"]);
    }

    [DockerFact]
    public async Task A_dry_run_changes_nothing_and_says_what_would_happen()
    {
        var t = await fx.SeedTenantAsync("primary", "dry");

        var report = await fx.Mover().MoveAsync(RefOf(fx, t), "two", dryRun: true, null, null, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.DryRun);
        report.Rows["accounts"].Should().Be(3);
        report.Detail.Should().Contain("Would fence");
        (await fx.DirectoryShardAsync(t)).Should().Be("primary");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(0);
    }

    [DockerFact]
    public async Task A_tenant_move_works_with_a_plain_runtime_role_under_row_level_security()
    {
        var t = await fx.SeedTenantAsync("primary", "rls");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = fx.AppOneConnection,
            ["ConnectionStrings:flowledger-shard-two"] = fx.AppTwoConnection,
            ["ConnectionStrings:directory"] = fx.DirectoryConnection,
            ["TenantProtection:Directory"] = "true",
            ["TenantProtection:Sharding"] = "true",
        }).Build();
        using var appShards = new LedgerShards(config);

        // Sanity: this role really is subject to the policies (a scoped-less raw read sees nothing).
        await using (var conn = new NpgsqlConnection(fx.AppOneConnection))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM accounts", conn);
            ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(0, "RLS hides every row from a connection that set no tenant");
        }

        var report = await fx.Mover(appShards).MoveAsync(RefOf(fx, t), "two", dryRun: false, TimeSpan.Zero, null, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.Moved, report.Detail);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(6);
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(0);
    }

    [DockerFact]
    public async Task While_fenced_requests_and_jobs_for_the_tenant_fail_closed()
    {
        var t = await fx.SeedTenantAsync("primary", "fence");
        var observed = new List<string>();
        var hooks = new ShardMoveHooks(Phase: async phase =>
        {
            if (phase != "fenced")
            {
                return;
            }

            // The resolver (every request, job and tool goes through it) refuses...
            var resolve = () => fx.Resolver.Resolve(t);
            resolve.Should().Throw<TenantMovingException>();
            observed.Add("resolver");

            // ...so no scoped context is built for the tenant (the request path)...
            await using var scope = fx.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = t;
            var request = () => scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            request.Should().Throw<TenantMovingException>();
            observed.Add("request");

            // ...nor an explicit per-tenant context (erasure, webhooks, tools).
            var explicitContext = () => fx.Contexts.ForTenant(t);
            explicitContext.Should().Throw<TenantMovingException>();
            observed.Add("explicit");
        });

        var report = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, hooks, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.Moved, report.Detail);
        observed.Should().Equal("resolver", "request", "explicit");
        fx.Resolver.Resolve(t).Should().Be("two", "the fence lifts the moment the pointer flips");
    }

    [DockerFact]
    public async Task A_write_that_gets_through_the_fence_aborts_the_move_and_loses_nothing()
    {
        var t = await fx.SeedTenantAsync("primary", "leak");
        var hooks = new ShardMoveHooks(AfterCopy: async (_, _) =>
        {
            // Simulates an in-flight request that opened its connection before the fence and writes to the source while it is being copied.
            await using var ctx = fx.Contexts.Unscoped("primary");
            ctx.Accounts.Add(Account.Create(TenantId.From(t), "leaked-write", AccountType.Checking, new Money(1m, Currency.Usd), TestClock.Provider));
            await ctx.SaveChangesAsync();
        });

        var report = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, hooks, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.AbortedWritesDuringFence);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(0, "the target copy was rolled back");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(7, "the source keeps everything, including the late write");
        (await fx.DirectoryShardAsync(t)).Should().Be("primary", "the fence is lifted");
        fx.Resolver.Resolve(t).Should().Be("primary");

        // A retry with nothing in flight succeeds and carries the late write along.
        var retry = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);
        retry.Outcome.Should().Be(ShardMoveOutcome.Moved, retry.Detail);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(7);
    }

    [DockerFact]
    public async Task A_verification_mismatch_rolls_the_target_back_and_serves_from_the_source_again()
    {
        var t = await fx.SeedTenantAsync("primary", "bad");
        var hooks = new ShardMoveHooks(AfterCopy: async (conn, tx) =>
        {
            await using var corrupt = new NpgsqlCommand($"UPDATE accounts SET name = 'corrupted' WHERE tenant_id = '{t}' AND id = (SELECT id FROM accounts WHERE tenant_id = '{t}' ORDER BY id LIMIT 1)", conn, tx);
            await corrupt.ExecuteNonQueryAsync();
        });

        var report = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, hooks, CancellationToken.None);

        report.Outcome.Should().Be(ShardMoveOutcome.AbortedVerifyMismatch);
        report.Detail.Should().Contain("accounts");
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(0);
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6);
        (await fx.DirectoryShardAsync(t)).Should().Be("primary");
        (await fx.PlainNamesAsync(t)).Should().Equal("bad-account-0", "bad-account-1", "bad-account-2");
    }

    [DockerFact]
    public async Task An_interrupted_move_stays_fenced_and_resumes_by_running_the_same_command_again()
    {
        var t = await fx.SeedTenantAsync("primary", "resume");
        var crashAfterFence = new ShardMoveHooks(Phase: phase => phase == "fenced" ? throw new ShardMoveInterruptedException(phase) : Task.CompletedTask);

        var crash = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, crashAfterFence, CancellationToken.None);
        await crash.Should().ThrowAsync<ShardMoveInterruptedException>();
        (await fx.DirectoryShardAsync(t)).Should().Be("moving:primary:two", "the marker is the durable resume state");
        var unavailable = () => fx.Resolver.Resolve(t);
        unavailable.Should().Throw<TenantMovingException>();

        // A different target while one is in flight is refused; the same target resumes.
        var other = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "primary", false, TimeSpan.Zero, null, CancellationToken.None);
        (await other.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*in progress*");

        // Crash again after the target copy is committed but before the flip: still fenced, source untouched.
        var crashAfterCopy = new ShardMoveHooks(Phase: phase => phase == "copied" ? throw new ShardMoveInterruptedException(phase) : Task.CompletedTask);
        var crash2 = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, crashAfterCopy, CancellationToken.None);
        await crash2.Should().ThrowAsync<ShardMoveInterruptedException>();
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(6, "the committed copy is there");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6, "the source is untouched until the flip");
        (await fx.DirectoryShardAsync(t)).Should().Be("moving:primary:two");

        var finished = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);

        finished.Outcome.Should().Be(ShardMoveOutcome.Moved, finished.Detail);
        finished.Resumed.Should().BeTrue();
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(6, "the leftover copy was discarded and redone, not doubled");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(0);
        (await fx.DirectoryShardAsync(t)).Should().Be("two");
    }

    [DockerFact]
    public async Task A_crash_after_the_flip_leaves_stray_source_rows_that_a_rerun_verifies_and_purges()
    {
        var t = await fx.SeedTenantAsync("primary", "stray");
        var crashAfterFlip = new ShardMoveHooks(Phase: phase => phase == "flipped" ? throw new ShardMoveInterruptedException(phase) : Task.CompletedTask);
        var crash = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, crashAfterFlip, CancellationToken.None);
        await crash.Should().ThrowAsync<ShardMoveInterruptedException>();

        (await fx.DirectoryShardAsync(t)).Should().Be("two");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6, "the source has not been purged yet");

        var dry = await fx.Mover().MoveAsync(RefOf(fx, t), "two", true, null, null, CancellationToken.None);
        dry.Detail.Should().Contain("stray");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6, "a dry run purges nothing");

        var rerun = await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);

        rerun.Outcome.Should().Be(ShardMoveOutcome.PurgedStrayCopies, rerun.Detail);
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(0);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(6);
        (await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None)).Outcome.Should().Be(ShardMoveOutcome.AlreadyOnTarget);
    }

    [DockerFact]
    public async Task Stray_rows_that_differ_from_the_served_copy_are_never_deleted()
    {
        var t = await fx.SeedTenantAsync("primary", "differ");
        var crashAfterFlip = new ShardMoveHooks(Phase: phase => phase == "flipped" ? throw new ShardMoveInterruptedException(phase) : Task.CompletedTask);
        var crash = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, crashAfterFlip, CancellationToken.None);
        await crash.Should().ThrowAsync<ShardMoveInterruptedException>();

        // The tenant kept writing on the new shard after the flip, so the old copy is stale.
        await using (var ctx = fx.Contexts.ForTenant(t))
        {
            ctx.Accounts.Add(Account.Create(TenantId.From(t), "newer", AccountType.Savings, new Money(1m, Currency.Usd), TestClock.Provider));
            await ctx.SaveChangesAsync();
        }

        var rerun = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);

        (await rerun.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*differ*");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6, "nothing was deleted");
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(7);
    }

    [DockerFact]
    public async Task A_running_sync_or_a_second_mover_means_writes_cannot_be_fenced_and_the_move_is_refused_untouched()
    {
        var t = await fx.SeedTenantAsync("primary", "locked");
        await using (var sync = await PostgresAdvisoryLock.TryAcquireAsync(fx.PrimaryConnection, "flowledger-sync:" + t))
        {
            sync.Should().NotBeNull();
            var act = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);
            (await act.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*sync*");
        }

        await using (var mover = await PostgresAdvisoryLock.TryAcquireAsync(fx.PrimaryConnection, "flowledger:shard-move:" + t.ToString("N")))
        {
            mover.Should().NotBeNull();
            var act = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None);
            (await act.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*Another move*");
        }

        (await fx.DirectoryShardAsync(t)).Should().Be("primary", "a refused move never fences");
        (await ShardMoveFixture.RowsOnAsync(fx.PrimaryConnection, t)).Should().Be(6);
    }

    [DockerFact]
    public async Task Moves_that_cannot_be_made_safely_are_refused()
    {
        var t = await fx.SeedTenantAsync("primary", "refuse");
        var unknownShard = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "ghost", false, TimeSpan.Zero, null, CancellationToken.None);
        (await unknownShard.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*not configured*");

        var unknownTenant = async () => await fx.Mover().MoveAsync(Guid.NewGuid(), "two", false, TimeSpan.Zero, null, CancellationToken.None);
        (await unknownTenant.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*directory*");

        var hugeWait = async () => await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.FromHours(2), null, CancellationToken.None);
        (await hugeWait.Should().ThrowAsync<ShardMoveRefusedException>()).WithMessage("*fence wait*");

        (await fx.Mover().MoveAsync(RefOf(fx, t), "primary", false, TimeSpan.Zero, null, CancellationToken.None)).Outcome.Should().Be(ShardMoveOutcome.AlreadyOnTarget);
        (await fx.DirectoryShardAsync(t)).Should().Be("primary");
    }

    [DockerFact]
    public async Task A_tenant_can_be_moved_back_and_the_data_round_trips()
    {
        var t = await fx.SeedTenantAsync("primary", "roundtrip");
        var original = await ShardMoveFixture.RawNamesAsync(fx.PrimaryConnection, t);

        (await fx.Mover().MoveAsync(RefOf(fx, t), "two", false, TimeSpan.Zero, null, CancellationToken.None)).Outcome.Should().Be(ShardMoveOutcome.Moved);
        (await fx.Mover().MoveAsync(RefOf(fx, t), "primary", false, TimeSpan.Zero, null, CancellationToken.None)).Outcome.Should().Be(ShardMoveOutcome.Moved);

        (await ShardMoveFixture.RawNamesAsync(fx.PrimaryConnection, t)).Should().Equal(original);
        (await ShardMoveFixture.RowsOnAsync(fx.TwoConnection, t)).Should().Be(0);
        (await fx.PlainNamesAsync(t)).Should().Equal("roundtrip-account-0", "roundtrip-account-1", "roundtrip-account-2");
    }
}
