using System.IO.Compression;
using System.Security.Cryptography;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Infrastructure.Tests.Sharding;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace FlowLedger.Infrastructure.Tests.TenantDirectory;

/// <summary>
/// Issue #315 restore drill, opt-in: restores a REAL backup folder (the CSV snapshot a scheduled backup writes) into a throwaway Postgres container (never any
/// running database), populates the directory with a throwaway key, turns column encryption and blind fingerprints on with a throwaway KEK and backfills, then re-keys
/// the restored tenant to its HMAC id, proves the application reads exactly the same data under the new id (a login resolves to it, the old id is refused), rolls it back and
/// proves the original state returns. Set <c>FLOWLEDGER_REKEY_DRILL_BACKUP</c> to a <c>backup-*</c> folder to run it; without it the test is a no-op, so CI and
/// contributors without a backup are unaffected. The household tenant is refused by design, so the drill pins the household to a different id (the restored database's
/// only tenant is the household of the instance it came from).
/// </summary>
public sealed class RestoredBackupRekeyDrillTests(ITestOutputHelper output)
{
    [DockerFact]
    public async Task A_restored_backup_survives_a_re_key_and_a_rollback_with_identical_application_reads()
    {
        var backup = Environment.GetEnvironmentVariable("FLOWLEDGER_REKEY_DRILL_BACKUP");
        if (string.IsNullOrWhiteSpace(backup) || !System.IO.Directory.Exists(backup))
        {
            output.WriteLine("FLOWLEDGER_REKEY_DRILL_BACKUP is not set: the restore drill is opt-in and was skipped.");
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), "flowledger-rekey-drill-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(work);
        using var cleanup = new WorkDirectory(work); // the restored copy of a real backup must not outlive the test
        var zip = Path.Combine(work, "restore.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var file in System.IO.Directory.GetFiles(backup).Where(f => f.EndsWith(".csv", StringComparison.Ordinal) || f.EndsWith("manifest.json", StringComparison.Ordinal)))
            {
                archive.CreateEntryFromFile(file, Path.GetFileName(file));
            }
        }

        await using var pg = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("flowledger_restore").WithUsername("drill").WithPassword("drill_password_local").Build();
        await pg.StartAsync();
        await using (var admin = new NpgsqlConnection(pg.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand("CREATE DATABASE flowledger_directory", admin);
            await create.ExecuteNonQueryAsync();
        }

        var restoreConnection = pg.GetConnectionString();
        var directoryConnection = new NpgsqlConnectionStringBuilder(restoreConnection) { Database = "flowledger_directory" }.ConnectionString;
        await using (var stream = File.OpenRead(zip))
        {
            var imported = await SnapshotImport.ImportZipAsync(restoreConnection, stream, work);
            imported.Ok.Should().BeTrue(string.Join("; ", imported.Problems));
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = restoreConnection,
            ["ConnectionStrings:directory"] = directoryConnection,
            ["TenantProtection:Directory"] = "true",
            ["TenantProtection:DirectoryKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["TenantProtection:ColumnEncryption"] = "true",
            ["TenantProtection:OwnedTextEncryption"] = "true",
            ["TenantProtection:TransactionTextEncryption"] = "true",
            ["TenantProtection:BlindFingerprint"] = "true",
            ["TenantEncryption:Enabled"] = "true",
            ["TenantEncryption:Kek"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Secrets:EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Tenancy:LegacyTenantId"] = Guid.NewGuid().ToString(), // the restored tenant is not the household of THIS drill host
            ["Database:AllowDestructive"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddScoped<SwitchableTenant>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<SwitchableTenant>());
        services.AddInfrastructure(config);
        await using var provider = services.BuildServiceProvider();
        await new DatabaseMigrationService(provider, NullLogger<DatabaseMigrationService>.Instance, config).StartAsync(CancellationToken.None);
        await new DirectoryMigrationHostedService(provider).StartAsync(CancellationToken.None);

        var before = await TableCountsAsync(restoreConnection);
        var tenantId = Guid.Parse((await ScalarAsync(restoreConnection, "SELECT id FROM tenants ORDER BY created_utc LIMIT 1"))!.ToString()!);
        output.WriteLine($"Restored {before.Values.Sum()} rows in {before.Count} tables; tenants: {await ScalarAsync(restoreConnection, "SELECT count(*) FROM tenants")}.");

        await using (var scope = provider.CreateAsyncScope())
        {
            var populated = await scope.ServiceProvider.GetRequiredService<DirectoryPopulator>().RunAsync(false);
            output.WriteLine($"Directory populated: {populated.TenantsCreated} tenant(s), {populated.LoginsCreated} login(s).");
            var fingerprints = await BlindFingerprintBackfill.Create(scope.ServiceProvider).RunAsync(false);
            output.WriteLine($"Blind fingerprints: {fingerprints.Sum(f => f.Rewritten)} rewritten.");
            var columns = await scope.ServiceProvider.GetRequiredService<ColumnEncryptionBackfill>().RunAsync(false, 500, null);
            output.WriteLine($"Column backfill: {columns.Sum(c => c.Encrypted)} value(s) encrypted.");
        }

        var digestBefore = await DigestAsync(provider, tenantId);
        output.WriteLine($"Application read digest before: {digestBefore.Rows} row(s), {digestBefore.Hash[..16]}...");
        digestBefore.Rows.Should().BeGreaterThan(0);

        await using var rekeyScope = provider.CreateAsyncScope();
        var rekeyer = rekeyScope.ServiceProvider.GetRequiredService<TenantRekeyer>();
        TenantDirectoryRecordRef(provider, tenantId, out var tenantRef, out var derived);
        var options = new RekeyOptions(false, Offline: true, Path.Combine(work, "artifacts"), Path.Combine(work, "snapshots"), FenceWait: TimeSpan.Zero, AllowUnreadableSecrets: true); // the stored webhook is sealed with the instance's own Secrets key, which a drill does not have

        var dry = await rekeyer.RunAsync(tenantRef, RekeyDirection.Forward, options with { DryRun = true }, null, CancellationToken.None);
        output.WriteLine("DRY RUN: " + dry.Detail);
        dry.Outcome.Should().Be(RekeyOutcome.DryRun);

        var forward = await rekeyer.RunAsync(tenantRef, RekeyDirection.Forward, options, null, CancellationToken.None);
        output.WriteLine("RE-KEY: " + forward.Detail);
        forward.Outcome.Should().Be(RekeyOutcome.Done, forward.Detail);
        foreach (var (table, rows) in forward.Rows.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            output.WriteLine($"  {table}: {rows}");
        }

        var digestAfter = await DigestAsync(provider, derived);
        output.WriteLine($"Application read digest under the new id: {digestAfter.Rows} row(s), {digestAfter.Hash[..16]}...");
        foreach (var (x, y) in digestBefore.Lines.Zip(digestAfter.Lines).Where(p => p.First != p.Second).Take(3))
        {
            output.WriteLine("DIFF before: " + x);
            output.WriteLine("DIFF after:  " + y);
        }

        digestAfter.Hash.Should().Be(digestBefore.Hash, "the application reads exactly the same data after the re-key");
        (await ScalarAsync(restoreConnection, $"SELECT count(*) FROM app_users WHERE tenant_id = '{derived}'")).Should().Be((await ScalarAsync(restoreConnection, "SELECT count(*) FROM app_users"))!);
        (await DigestAsync(provider, tenantId)).Rows.Should().Be(0, "the old id reads nothing");
        provider.GetRequiredService<LedgerIdentityCache>().IsBlocked(tenantId).Should().BeTrue();
        var refs = new DirectoryTenantRefResolver(provider.GetRequiredService<DirectoryDb>(), provider.GetRequiredService<ILedgerTenantIdDeriver>(), TestClock.Provider);
        (await refs.ResolveAsync(derived, CancellationToken.None)).Should().Be(tenantRef, "a login's tenant resolves through the directory to the derived id");
        (await refs.ResolveAsync(tenantId, CancellationToken.None)).Should().BeNull();
        System.IO.Directory.GetDirectories(Path.Combine(work, "snapshots")).Should().HaveCountGreaterThanOrEqualTo(2);

        var back = await rekeyer.RunAsync(tenantRef, RekeyDirection.Back, options, null, CancellationToken.None);
        output.WriteLine("ROLLBACK: " + back.Detail);
        back.Outcome.Should().Be(RekeyOutcome.Done, back.Detail);
        (await DigestAsync(provider, tenantId)).Hash.Should().Be(digestBefore.Hash, "the rollback restores the original reads");
        var after = await TableCountsAsync(restoreConnection);
        foreach (var table in before.Keys.Where(k => !k.Contains("audit", StringComparison.Ordinal) && !k.Contains("job", StringComparison.Ordinal)))
        {
            after[table].Should().Be(before[table], $"{table} has the rows it had before the re-key");
        }
    }

    private sealed class WorkDirectory(string path) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
                // best effort: a locked temp file is not worth failing the drill
            }
        }
    }

    private static void TenantDirectoryRecordRef(ServiceProvider provider, Guid legacy, out Guid tenantRef, out Guid derived)
    {
        using var db = provider.GetRequiredService<DirectoryDb>().Create();
        tenantRef = db.Tenants.AsNoTracking().First(t => t.LegacyTenantId == legacy).TenantRef;
        derived = provider.GetRequiredService<ILedgerTenantIdDeriver>().Derive(tenantRef);
    }

    private sealed record Digest(int Rows, string Hash, IReadOnlyList<string> Lines);

    /// <summary>What the application reads for the tenant: every column of every account and transaction (decrypted by the interceptors) except the tenant id, hashed.</summary>
    private static async Task<Digest> DigestAsync(ServiceProvider provider, Guid tenant)
    {
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = tenant;
        var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        var lines = new List<string>();
        foreach (var a in await db.Accounts.AsNoTracking().ToListAsync())
        {
            lines.Add("a|" + string.Join("|", db.Entry(a).Properties.Where(p => p.Metadata.Name != "TenantId" && !p.Metadata.IsConcurrencyToken).Select(p => p.CurrentValue)));
        }

        foreach (var t in await db.Transactions.AsNoTracking().ToListAsync())
        {
            lines.Add("t|" + string.Join("|", db.Entry(t).Properties.Where(p => p.Metadata.Name != "TenantId" && !p.Metadata.IsConcurrencyToken).Select(p => p.CurrentValue)));
        }

        lines.Sort(StringComparer.Ordinal);
        return new Digest(lines.Count, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)))), lines);
    }

    private static async Task<Dictionary<string, long>> TableCountsAsync(string connection)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE'", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                tables.Add(r.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", conn);
            result[table] = Convert.ToInt64(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        return result;
    }

    private static async Task<object?> ScalarAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }
}
