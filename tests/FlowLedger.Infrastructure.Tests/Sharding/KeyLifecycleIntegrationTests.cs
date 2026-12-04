using System.Security.Cryptography;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel;
using FlowLedger.SharedKernel.Encryption;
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
/// ADR 0023 P6 against two REAL Postgres servers (primary + directory on one, shard "two" on the other) with the envelope cipher and column
/// encryption ON, wired through <c>AddInfrastructure</c>. One instance per test class: the KEK rotation test re-wraps every key, so it must not
/// share a fixture with the others.
/// </summary>
public sealed class KeyLifecycleFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _one = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_primary").WithUsername("primary_user").WithPassword("primary_password_local").Build();

    private readonly PostgreSqlContainer _two = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_two").WithUsername("shard_two_user").WithPassword("shard_two_password_local").Build();

    public static readonly string Kek1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public static readonly string Kek2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private readonly string _directoryKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    internal ServiceProvider Services { get; private set; } = null!;

    public string PrimaryConnection => _one.GetConnectionString();

    public string TwoConnection => _two.GetConnectionString();

    public string DirectoryConnection { get; private set; } = string.Empty;

    internal ServiceProvider Build(string kek, string? previous = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = PrimaryConnection,
            ["ConnectionStrings:flowledger-shard-two"] = TwoConnection,
            ["ConnectionStrings:directory"] = DirectoryConnection,
            ["TenantProtection:Directory"] = "true",
            ["TenantProtection:DirectoryKey"] = _directoryKey,
            ["TenantProtection:Sharding"] = "true",
            ["TenantProtection:ColumnEncryption"] = "true",
            ["TenantEncryption:Enabled"] = "true",
            ["AccountLifecycle:SelfDelete:Enabled"] = "true",
            ["TenantEncryption:Kek"] = kek,
            ["TenantEncryption:KekPrevious"] = previous,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddScoped<SwitchableTenant>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<SwitchableTenant>());
        services.AddInfrastructure(config);
        return services.BuildServiceProvider();
    }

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
        Services = Build(Kek1, Kek2); // the second KEK is only a "previous" slot, so a rotation to it (and back) can be tested without a second host
        var config = Services.GetRequiredService<IConfiguration>();
        await new DatabaseMigrationService(Services, NullLogger<DatabaseMigrationService>.Instance, config).StartAsync(CancellationToken.None);
        await new DirectoryMigrationHostedService(Services).StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await Task.WhenAll(_one.DisposeAsync().AsTask(), _two.DisposeAsync().AsTask());
    }

    internal static async Task AssignAsync(ServiceProvider services, Guid ledgerTenant, string shard)
    {
        await using (var db = services.GetRequiredService<DirectoryDb>().Create())
        {
            var tenantRef = new Guid(RandomNumberGenerator.GetBytes(16));
            db.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = ledgerTenant, Status = "active", CreatedUtc = TestClock.Provider.GetUtcNow() });
            db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = shard, AssignedUtc = TestClock.Provider.GetUtcNow() });
            await db.SaveChangesAsync();
        }

        await using var host = services.GetRequiredService<HostDb>().Create();
        host.AppUsers.Add(AppUserRecord.Create(Guid.NewGuid(), "test", "sub-" + ledgerTenant, null, null, ledgerTenant, false, FlowLedger.Application.Features.Users.TenantRole.Owner));
        await host.SaveChangesAsync();
        services.GetRequiredService<FlowLedger.Infrastructure.Sharding.ITenantShardResolver>().InvalidateAll();
    }

    internal static AsyncServiceScope ScopeFor(ServiceProvider services, Guid tenant)
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = tenant;
        return scope;
    }

    internal static async Task SeedAsync(ServiceProvider services, Guid tenant, params string[] names)
    {
        await using var scope = ScopeFor(services, tenant);
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        foreach (var name in names)
        {
            db.Accounts.Add(ShardingFixture.NewAccount(tenant, name));
        }

        await db.SaveChangesAsync();
    }

    /// <summary><see cref="BackupRunner"/> allows one run per process (a static gate), and other test classes run backups in parallel: wait for the gate instead of failing.</summary>
    internal static async Task<BackupRunResult> RunBackupAsync(BackupRunner runner)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var result = await runner.RunAsync();
            if (result.Error?.Contains("already running", StringComparison.Ordinal) != true)
            {
                return result;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("The backup gate stayed busy.");
    }

    internal static async Task<List<string>> RawNamesAsync(string connection, Guid tenant)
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

    internal static async Task<List<string>> ReadNamesAsync(ServiceProvider services, Guid tenant)
    {
        await using var scope = ScopeFor(services, tenant);
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        return (await db.Accounts.AsNoTracking().ToListAsync()).Select(a => a.Name).Order(StringComparer.Ordinal).ToList();
    }
}

public sealed class DekRotationAndShredIntegrationTests(KeyLifecycleFixture fx) : IClassFixture<KeyLifecycleFixture>
{
    [DockerFact]
    public async Task Kek_rotation_rewraps_every_tenants_keys_and_data_stays_readable_on_both_shards()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, a, "primary");
        await KeyLifecycleFixture.AssignAsync(fx.Services, b, "two");
        await KeyLifecycleFixture.SeedAsync(fx.Services, a, "kek-a");
        await KeyLifecycleFixture.SeedAsync(fx.Services, b, "kek-b");
        var ciphertext = await KeyLifecycleFixture.RawNamesAsync(fx.TwoConnection, b);
        ciphertext.Single().Should().StartWith("e1:1:", "column encryption is on");

        // An operator host that now holds the NEW kek as current and the old one as previous. Built by hand over the same stores so the test
        // does not add another EF service provider (EF refuses more than twenty per process).
        await using var scope = fx.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<ITenantKeyStore>();
        var newProvider = new LocalKeyProvider(Convert.FromBase64String(KeyLifecycleFixture.Kek2), [Convert.FromBase64String(KeyLifecycleFixture.Kek1)]);
        var newKeys = new TenantKeyManager(newProvider, store, new NullDekUnwrapAuditor(), TestClock.Provider, TimeSpan.FromMinutes(5));
        var lifecycle = new KeyLifecycle(
            sp.GetRequiredService<DirectoryDb>(), newKeys, newProvider, store, sp.GetRequiredService<ILedgerTenantIdDeriver>(), null,
            sp.GetRequiredService<ITenantErasure>(), sp.GetService<FlowLedger.Infrastructure.HostStores.IAuditLog>(), TestClock.Provider, true, false);

        var dry = await lifecycle.RotateKekAsync(dryRun: true, CancellationToken.None);
        dry.KeysOnOtherKek.Should().BeGreaterThanOrEqualTo(2);
        dry.Rewrapped.Should().Be(0);
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE kek_id <> '{dry.CurrentKekId}'"))
            .Should().Be(dry.KeysOnOtherKek, "a dry run writes nothing");

        var report = await lifecycle.RotateKekAsync(dryRun: false, CancellationToken.None);
        report.Failures.Should().BeEmpty();
        report.Rewrapped.Should().Be(dry.KeysOnOtherKek);
        report.Remaining.Should().Be(0);
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE kek_id <> '{report.CurrentKekId}'")).Should().Be(0);

        // Idempotent.
        (await lifecycle.RotateKekAsync(dryRun: false, CancellationToken.None)).Rewrapped.Should().Be(0);

        // Ciphertext is untouched (only the DEK wrapping changed) and the rotated host reads everything (every key is now on the new KEK).
        (await KeyLifecycleFixture.RawNamesAsync(fx.TwoConnection, b)).Should().Equal(ciphertext);
        var accountId = Guid.Parse((await ScalarAsync(fx.TwoConnection, $"SELECT id::text FROM accounts WHERE tenant_id = '{b}' LIMIT 1"))!);
        new EnvelopeCipher(newKeys).Decrypt(ciphertext.Single(), new EncryptionContext(b, "accounts", "name", accountId.ToString("D"))).Should().Be("kek-b");
        (await KeyLifecycleFixture.ReadNamesAsync(fx.Services, a)).Should().Equal("kek-a"); // the original host still reads it through its previous-KEK slot

        // The audit trail records the rotation.
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action = 'key.kek-rotate'")).Should().BeGreaterThanOrEqualTo(1);

        // Put every key back on the original KEK so the other tests in this class see the state they expect.
        await using var scope2 = fx.Services.CreateAsyncScope();
        (await scope2.ServiceProvider.GetRequiredService<KeyLifecycle>().RotateKekAsync(dryRun: false, CancellationToken.None)).Remaining.Should().Be(0);
    }

    [DockerFact]
    public async Task Dek_rotation_reencrypts_only_that_tenant_on_its_shard_and_everything_stays_readable()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, a, "primary");
        await KeyLifecycleFixture.AssignAsync(fx.Services, b, "two");
        await KeyLifecycleFixture.SeedAsync(fx.Services, a, "dek-a");
        await KeyLifecycleFixture.SeedAsync(fx.Services, b, "dek-b1", "dek-b2", "dek-b3");
        (await KeyLifecycleFixture.RawNamesAsync(fx.TwoConnection, b)).Should().OnlyContain(n => n.StartsWith("e1:1:", StringComparison.Ordinal));

        await using var scope = fx.Services.CreateAsyncScope();
        var lifecycle = scope.ServiceProvider.GetRequiredService<KeyLifecycle>();

        var dry = await lifecycle.RotateDekAsync(b, resume: false, dryRun: true, 2, CancellationToken.None);
        dry.CreatedVersion.Should().BeFalse();
        dry.Columns.Single(c => c.Table == "accounts" && c.Column == "name").Found.Should().Be(0, "a dry run against the newest version has nothing older to count");
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{b}'")).Should().Be(1);

        var report = await lifecycle.RotateDekAsync(b, resume: false, dryRun: false, batchSize: 2, CancellationToken.None);

        report.NewVersion.Should().Be(2);
        report.CreatedVersion.Should().BeTrue();
        report.Remaining.Should().Be(0);
        report.Columns.Single(c => c.Table == "accounts" && c.Column == "name").Rewritten.Should().Be(3);
        (await KeyLifecycleFixture.RawNamesAsync(fx.TwoConnection, b)).Should().OnlyContain(n => n.StartsWith("e1:2:", StringComparison.Ordinal));
        (await KeyLifecycleFixture.RawNamesAsync(fx.PrimaryConnection, a)).Should().OnlyContain(n => n.StartsWith("e1:1:", StringComparison.Ordinal), "another tenant is untouched");
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{b}'")).Should().Be(2, "old versions are kept");
        (await KeyLifecycleFixture.ReadNamesAsync(fx.Services, b)).Should().Equal("dek-b1", "dek-b2", "dek-b3");
        (await KeyLifecycleFixture.ReadNamesAsync(fx.Services, a)).Should().Equal("dek-a");

        // Idempotent and resumable: a second pass (and --resume) finds nothing left.
        var again = await lifecycle.RotateDekAsync(b, resume: true, dryRun: false, 2, CancellationToken.None);
        again.CreatedVersion.Should().BeFalse();
        again.Columns.Sum(c => c.Rewritten).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action = 'key.dek-rotate'")).Should().BeGreaterThanOrEqualTo(1);
    }

    [DockerFact]
    public async Task Dek_rotation_leaves_an_envelope_that_does_not_authenticate_and_reports_it()
    {
        var t = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, t, "two");
        await KeyLifecycleFixture.SeedAsync(fx.Services, t, "good", "tampered");
        await ShardingFixture.CountAsync(fx.TwoConnection,
            $"WITH u AS (UPDATE accounts SET name = 'e1:1:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA' WHERE tenant_id = '{t}' AND id = (SELECT id FROM accounts WHERE tenant_id = '{t}' ORDER BY id LIMIT 1) RETURNING 1) SELECT count(*) FROM u");

        await using var scope = fx.Services.CreateAsyncScope();
        var report = await scope.ServiceProvider.GetRequiredService<KeyLifecycle>().RotateDekAsync(t, resume: false, dryRun: false, 100, CancellationToken.None);

        report.Failed.Should().Be(1);
        report.Remaining.Should().Be(1, "the unreadable envelope stays on the old version, visibly");
        report.Columns.Single(c => c.Table == "accounts" && c.Column == "name").Rewritten.Should().Be(1);
    }

    [DockerFact]
    public async Task Rotating_the_dek_of_a_tenant_without_keys_is_refused()
    {
        await using var scope = fx.Services.CreateAsyncScope();
        var act = async () => await scope.ServiceProvider.GetRequiredService<KeyLifecycle>().RotateDekAsync(Guid.NewGuid(), false, false, 100, CancellationToken.None);
        await act.Should().ThrowAsync<KeyOperationRefusedException>();
    }

    [DockerFact]
    public async Task Crypto_shred_needs_the_token_and_then_makes_the_ciphertext_undecryptable_and_erases_the_rows_on_the_tenants_shard()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, a, "primary");
        await KeyLifecycleFixture.AssignAsync(fx.Services, b, "two");
        await KeyLifecycleFixture.SeedAsync(fx.Services, a, "survivor");
        await KeyLifecycleFixture.SeedAsync(fx.Services, b, "doomed-1", "doomed-2");

        // What a backup of shard two would hold for B, captured before the shred.
        var accountId = Guid.Parse((await ScalarAsync(fx.TwoConnection, $"SELECT id::text FROM accounts WHERE tenant_id = '{b}' ORDER BY id LIMIT 1"))!);
        var ciphertext = (await ScalarAsync(fx.TwoConnection, $"SELECT name FROM accounts WHERE id = '{accountId}'"))!;
        var context = new EncryptionContext(b, "accounts", "name", accountId.ToString("D"));
        var cipher = fx.Services.GetRequiredService<IEnvelopeCipher>();
        cipher.Decrypt(ciphertext, context).Should().StartWith("doomed", "decryptable before the shred");

        await using var scope = fx.Services.CreateAsyncScope();
        var lifecycle = scope.ServiceProvider.GetRequiredService<KeyLifecycle>();

        var preview = await lifecycle.CryptoShredAsync(b, confirmation: null, CancellationToken.None);
        preview.Executed.Should().BeFalse();
        preview.ConfirmationToken.Should().Be(KeyLifecycle.ConfirmationTokenFor(b));
        var wrong = await lifecycle.CryptoShredAsync(b, KeyLifecycle.ConfirmationTokenFor(a), CancellationToken.None);
        wrong.Executed.Should().BeFalse("a token for another tenant is useless");
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{b}'")).Should().Be(1);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(2);

        var report = await lifecycle.CryptoShredAsync(b, preview.ConfirmationToken, CancellationToken.None);

        report.Executed.Should().BeTrue();
        report.KeyVersionsDestroyed.Should().Be(1);
        report.Erasure!.RowsDeleted["accounts"].Should().Be(2);
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{b}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{b}'")).Should().Be(0);

        // The captured ciphertext (a backup, a leaked dump) can never be opened again, and trying does not mint a new key.
        var open = () => cipher.Decrypt(ciphertext, context);
        open.Should().Throw<EnvelopeDecryptionException>();
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{b}'")).Should().Be(0);

        // Another tenant is untouched.
        (await KeyLifecycleFixture.ReadNamesAsync(fx.Services, a)).Should().Equal("survivor");

        // Audited, and the audit record survives the erasure (it carries no tenant id).
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action LIKE 'tenant.crypto-shred.%' AND tenant_id IS NULL")).Should().BeGreaterThanOrEqualTo(3);

        // Re-running is a no-op that still succeeds (nothing left to destroy or erase).
        var rerun = await lifecycle.CryptoShredAsync(b, preview.ConfirmationToken, CancellationToken.None);
        rerun.Executed.Should().BeTrue();
        rerun.KeyVersionsDestroyed.Should().Be(0);
    }

    [DockerFact]
    public async Task Crypto_shred_refuses_the_household_tenant_and_changes_nothing()
    {
        var household = TenancySettings.Legacy(fx.Services.GetRequiredService<IConfiguration>()).LegacyTenantId;
        await using var scope = fx.Services.CreateAsyncScope();
        var act = async () => await scope.ServiceProvider.GetRequiredService<KeyLifecycle>().CryptoShredAsync(household, KeyLifecycle.ConfirmationTokenFor(household), CancellationToken.None);
        await act.Should().ThrowAsync<KeyOperationRefusedException>();
    }

    [DockerFact]
    public async Task The_scheduled_backup_includes_a_verified_directory_snapshot_with_the_wrapped_keys_and_its_drill_passes()
    {
        var t = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, t, "primary");
        await KeyLifecycleFixture.SeedAsync(fx.Services, t, "dir-backup");

        var root = Path.Combine(Path.GetTempPath(), "fl-dir-bk-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new BackupSettings(root, null, null, null, "restic", 30, true);
            var runner = new BackupRunner(fx.PrimaryConnection, settings, new BackupRunStore(fx.PrimaryConnection), NullLogger.Instance)
            {
                DirectoryConnection = fx.DirectoryConnection,
            };

            var result = await KeyLifecycleFixture.RunBackupAsync(runner);

            result.Ok.Should().BeTrue(result.Error);
            result.DrillOk.Should().BeTrue();
            var snapshot = Directory.GetDirectories(Path.Combine(root, "directory"), "backup-*").Should().ContainSingle().Subject;
            (await DatabaseSnapshotService.VerifyAsync(snapshot)).Ok.Should().BeTrue();
            var keys = await File.ReadAllTextAsync(Path.Combine(snapshot, "tenant_keys.csv"));
            keys.Should().Contain(t.ToString("D"), "the wrapped DEKs live in the directory database");
            File.Exists(Path.Combine(snapshot, "shards.csv")).Should().BeTrue("the tenant to shard map is part of the backup");
            File.Exists(Path.Combine(root, "directory", Path.GetFileName(snapshot), "manifest.json")).Should().BeTrue();

            // The drill itself, on its own: restores into a scratch database and compares counts.
            var drill = await SnapshotRestoreDrill.RunDirectoryAsync(fx.DirectoryConnection, snapshot, "flowledger_dirdrill_test");
            drill.Ok.Should().BeTrue(string.Join("; ", drill.Problems));
            drill.Tables.Should().Contain(x => x.Table == "tenant_keys" && x.Ok);

            // A corrupted directory snapshot fails the drill instead of passing silently.
            await File.AppendAllTextAsync(Path.Combine(snapshot, "tenant_keys.csv"), "tamper\n");
            (await SnapshotRestoreDrill.RunDirectoryAsync(fx.DirectoryConnection, snapshot, "flowledger_dirdrill_test")).Ok.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task<string?> ScalarAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (string?)await cmd.ExecuteScalarAsync();
    }
}

/// <summary>Crypto-shred with the protection flags off: no database needed, the report must say plainly what the shred does not protect.</summary>
public sealed class CryptoShredFlagTests
{
    private sealed class FakeErasure : ITenantErasure
    {
        public int Erased { get; private set; }

        public string? RefusalFor(Guid tenantId) => tenantId == Guid.Empty ? "no" : null;

        public Task<TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default)
        {
            Erased++;
            return Task.FromResult(new TenantErasureResult(tenantId, new Dictionary<string, int> { ["accounts"] = 0 }, 0, TestClock.Provider.GetUtcNow()));
        }
    }

    private static (KeyLifecycle Lifecycle, FakeErasure Erasure, InMemoryTenantKeyStore Store, TenantKeyManager Keys) Build(bool columns, bool blind)
    {
        var store = new InMemoryTenantKeyStore();
        var provider = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        var keys = new TenantKeyManager(provider, store, new NullDekUnwrapAuditor(), TestClock.Provider, TimeSpan.FromMinutes(5));
        var erasure = new FakeErasure();
        var lifecycle = new KeyLifecycle(
            new DirectoryDb("Host=localhost;Database=unused;Username=u;Password=p"), keys, provider, store,
            new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32)), null, erasure, null, TestClock.Provider, columns, blind);
        return (lifecycle, erasure, store, keys);
    }

    [Fact]
    public async Task Without_the_token_nothing_is_destroyed_or_erased()
    {
        var (lifecycle, erasure, store, keys) = Build(columns: true, blind: false);
        var tenant = Guid.NewGuid();
        keys.Current(tenant);

        var report = await lifecycle.CryptoShredAsync(tenant, "wrong", CancellationToken.None);

        report.Executed.Should().BeFalse();
        report.KeyVersionsDestroyed.Should().Be(1, "the preview says how many versions would go");
        store.GetKeys(tenant).Should().HaveCount(1);
        erasure.Erased.Should().Be(0);
    }

    [Fact]
    public async Task With_the_token_keys_go_and_the_erase_runs_and_flags_off_are_called_out()
    {
        var (lifecycle, erasure, store, keys) = Build(columns: false, blind: true);
        var tenant = Guid.NewGuid();
        keys.Current(tenant);

        var report = await lifecycle.CryptoShredAsync(tenant, KeyLifecycle.ConfirmationTokenFor(tenant), CancellationToken.None);

        report.Executed.Should().BeTrue();
        store.GetKeys(tenant).Should().BeEmpty();
        erasure.Erased.Should().Be(1);
        report.Warnings.Should().Contain(w => w.Contains("PLAINTEXT", StringComparison.Ordinal), "column encryption is off, so backups stay readable");
        report.Warnings.Should().Contain(w => w.Contains("blind", StringComparison.OrdinalIgnoreCase), "blind fingerprints become unjoinable");
    }

    [Fact]
    public void The_token_is_bound_to_the_tenant()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        KeyLifecycle.ConfirmationTokenFor(a).Should().NotBe(KeyLifecycle.ConfirmationTokenFor(b)).And.StartWith("shred-");
    }
}
