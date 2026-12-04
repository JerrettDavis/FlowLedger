using System.Text.Json;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace FlowLedger.Infrastructure.DataSafety;

/// <param name="LiveRows">Row count of the same table in the live database at drill time (null when not compared). Informational: live may legitimately differ from a snapshot taken earlier.</param>
public sealed record DrillTableResult(string Table, long ExpectedRows, long RestoredRows, bool Ok, long? LiveRows = null)
{
    /// <summary>True when the live table has fewer rows than were restored, i.e. rows existed in the snapshot that the live database no longer has.</summary>
    public bool LiveBehindRestore => LiveRows is { } l && l < RestoredRows;
}

/// <param name="RawObjectsVerified">Raw provider-payload objects whose content hash matched their key (0 when the archive was not checked).</param>
/// <param name="RawArchiveChecked">True when a raw archive directory was configured and hash-checked.</param>
/// <param name="RawObjectsSealed">Encrypted raw objects, counted but not hash-checked (that needs the key ring).</param>
public sealed record RestoreDrillResult(
    bool Ok, string ScratchDatabase, bool ScratchKept, IReadOnlyList<DrillTableResult> Tables, IReadOnlyList<string> Problems, int RawObjectsVerified = 0,
    bool RawArchiveChecked = false, int RawObjectsSealed = 0);

/// <summary>
/// Proves a snapshot can actually be restored: it creates a scratch database, applies EF migrations up to the
/// snapshot's last applied migration, COPYs every table back in, and compares row counts with the manifest.
/// The live database is never touched and the scratch name must never equal it.
/// This same path is the disaster-recovery restore (use <c>keep: true</c> and promote the scratch database).
/// </summary>
internal static class SnapshotRestoreDrill
{
    private static readonly System.Text.RegularExpressions.Regex SafeIdentifier = new("^[A-Za-z_][A-Za-z0-9_]{0,62}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));

    internal static readonly string[] SkippedTables = ["__EFMigrationsHistory"];

    public static async Task<RestoreDrillResult> RunAsync(
        string liveConnectionString,
        string snapshotDir,
        string scratchDatabase = "flowledger_drill",
        bool keep = false,
        CancellationToken ct = default,
        string? rawArchiveDir = null,
        string? drillConnectionString = null)
    {
        var problems = new List<string>();
        var live = new NpgsqlConnectionStringBuilder(liveConnectionString);
        if (string.Equals(live.Database, scratchDatabase, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to drill into the live database.");
        }

        var verify = await DatabaseSnapshotService.VerifyAsync(snapshotDir, ct);
        if (!verify.Ok)
        {
            return new RestoreDrillResult(false, scratchDatabase, false, [], verify.Problems);
        }

        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(
            await File.ReadAllTextAsync(Path.Combine(snapshotDir, DatabaseSnapshotService.ManifestFileName), ct))!;

        // #320: the scratch database is created, loaded and dropped with the optional privileged drill role (CREATEDB + SET session_replication_role),
        // so the NOBYPASSRLS runtime role never needs those rights. Live counts below still use the live (runtime) connection.
        var drillConnection = DrillConnection(liveConnectionString, drillConnectionString);
        var admin = new NpgsqlConnectionStringBuilder(drillConnection) { Database = "postgres", Pooling = false };
        var scratch = new NpgsqlConnectionStringBuilder(drillConnection) { Database = scratchDatabase, Pooling = false };

        await using (var conn = new NpgsqlConnection(admin.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDatabase}\" WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{scratchDatabase}\"", conn);
            await create.ExecuteNonQueryAsync(ct);
        }

        var results = new List<DrillTableResult>();
        try
        {
            await MigrateForRestoreAsync(scratch.ConnectionString, manifest, ct);

            results.AddRange(await LoadTablesAsync(scratch.ConnectionString, snapshotDir, manifest, problems, ct));
            results = await AddLiveCountsAsync(liveConnectionString, results, ct);
        }
        catch (Exception ex)
        {
            problems.Add("Restore failed: " + ex.Message);
        }
        finally
        {
            if (!keep)
            {
                await using var conn = new NpgsqlConnection(admin.ConnectionString);
                await conn.OpenAsync(CancellationToken.None);
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDatabase}\" WITH (FORCE)", conn);
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }

        var rawVerified = 0;
        var rawSealed = 0;
        var rawChecked = false;
        if (!string.IsNullOrWhiteSpace(rawArchiveDir))
        {
            var raw = RawArchiveIntegrity.Verify(rawArchiveDir);
            rawVerified = raw.Verified;
            rawSealed = raw.SkippedEncrypted;
            rawChecked = true;
            problems.AddRange(raw.Problems);
        }

        return new RestoreDrillResult(problems.Count == 0, scratchDatabase, keep, results, problems, rawVerified, rawChecked, rawSealed);
    }

    /// <summary>
    /// The restore drill of the tenant directory database (ADR 0023 P6): restores a snapshot of the <c>directory</c> schema (logins, tenant to shard
    /// map, billing state and the wrapped DEKs) into a scratch database migrated with the directory's own migrations, and compares row counts with
    /// the manifest. Same safeguards as <see cref="RunAsync"/>: the live database is never touched and the scratch name must differ from it.
    /// </summary>
    public static async Task<RestoreDrillResult> RunDirectoryAsync(
        string liveConnectionString, string snapshotDir, string scratchDatabase, CancellationToken ct = default, string? drillConnectionString = null)
    {
        var problems = new List<string>();
        var live = new NpgsqlConnectionStringBuilder(liveConnectionString);
        if (string.Equals(live.Database, scratchDatabase, StringComparison.OrdinalIgnoreCase) || !SafeIdentifier.IsMatch(scratchDatabase))
        {
            throw new InvalidOperationException("Refusing to drill into the live database (or an unsafe scratch name).");
        }

        var verify = await DatabaseSnapshotService.VerifyAsync(snapshotDir, ct);
        if (!verify.Ok)
        {
            return new RestoreDrillResult(false, scratchDatabase, false, [], verify.Problems);
        }

        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(
            await File.ReadAllTextAsync(Path.Combine(snapshotDir, DatabaseSnapshotService.ManifestFileName), ct))!;
        var drillConnection = DrillConnection(liveConnectionString, drillConnectionString);
        var admin = new NpgsqlConnectionStringBuilder(drillConnection) { Database = "postgres", Pooling = false };
        var scratch = new NpgsqlConnectionStringBuilder(drillConnection) { Database = scratchDatabase, Pooling = false };

        await using (var conn = new NpgsqlConnection(admin.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDatabase}\" WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{scratchDatabase}\"", conn);
            await create.ExecuteNonQueryAsync(ct);
        }

        var results = new List<DrillTableResult>();
        try
        {
            await using (var directory = new FlowLedger.Infrastructure.TenantDirectory.DirectoryDb(scratch.ConnectionString).Create())
            {
                await directory.Database.MigrateAsync(ct);
            }

            results.AddRange(await LoadTablesAsync(scratch.ConnectionString, snapshotDir, manifest, problems, ct, "directory"));
            try
            {
                await using var liveConn = new NpgsqlConnection(live.ConnectionString);
                await liveConn.OpenAsync(ct);
                for (var i = 0; i < results.Count; i++)
                {
                    await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM \"directory\".\"{results[i].Table}\"", liveConn);
                    results[i] = results[i] with { LiveRows = (long)(await cmd.ExecuteScalarAsync(ct))! };
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                // live counts are informational; never fail the drill on them
            }
        }
        catch (Exception ex)
        {
            problems.Add("Restore failed: " + ex.Message);
        }
        finally
        {
            await using var conn = new NpgsqlConnection(admin.ConnectionString);
            await conn.OpenAsync(CancellationToken.None);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDatabase}\" WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }

        return new RestoreDrillResult(problems.Count == 0, scratchDatabase, false, results, problems);
    }

    /// <summary>The connection that creates, loads and drops the scratch database: the dedicated drill role when one is configured, else the live connection (the pre-#320 behaviour).</summary>
    internal static string DrillConnection(string liveConnectionString, string? drillConnectionString)
    {
        if (string.IsNullOrWhiteSpace(drillConnectionString))
        {
            return liveConnectionString;
        }

        // The drill role may differ in user and password, never in server: a scratch database is only ever created on the cluster being drilled.
        var live = new NpgsqlConnectionStringBuilder(liveConnectionString);
        var drill = new NpgsqlConnectionStringBuilder(drillConnectionString);
        if (!string.Equals(live.Host, drill.Host, StringComparison.OrdinalIgnoreCase) || live.Port != drill.Port)
        {
            throw new InvalidOperationException("The restore-drill connection must target the same PostgreSQL server (host and port) as the database being drilled.");
        }

        return drillConnectionString;
    }

    /// <summary>Adds the live row count of each drilled table. A failure to read live counts never fails the drill.</summary>
    private static async Task<List<DrillTableResult>> AddLiveCountsAsync(string liveConnectionString, List<DrillTableResult> results, CancellationToken ct)
    {
        try
        {
            await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(liveConnectionString, "restore-drill", ct);
            var withLive = new List<DrillTableResult>(results.Count);
            foreach (var r in results)
            {
                await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM \"{r.Table}\"", conn);
                withLive.Add(r with { LiveRows = (long)(await cmd.ExecuteScalarAsync(ct))! });
            }

            return withLive;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            return results;
        }
    }

    /// <summary>COPYs every manifest table (except migration history/settings) from CSV into the target and checks row counts.</summary>
    internal static async Task<List<DrillTableResult>> LoadTablesAsync(
        string connectionString, string snapshotDir, SnapshotManifest manifest, List<string> problems, CancellationToken ct, string schema = "public")
    {
        if (!SafeIdentifier.IsMatch(schema))
        {
            throw new InvalidOperationException("Unsafe schema name.");
        }

        // The manifest and CSV headers come from an uploaded bundle: only plain identifiers are ever interpolated into SQL.
        foreach (var t in manifest.Tables)
        {
            if (!SafeIdentifier.IsMatch(t.Table))
            {
                throw new InvalidOperationException($"Refusing bundle: unsafe table name '{t.Table}'.");
            }
        }

        var results = new List<DrillTableResult>();
        await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(connectionString, "restore-drill", ct);
        await using (var rep = new NpgsqlCommand("SET session_replication_role = replica", conn))
        {
            await rep.ExecuteNonQueryAsync(ct); // skip FK checks while loading; counts verify completeness
        }

        foreach (var t in manifest.Tables.Where(t => !SkippedTables.Contains(t.Table)))
        {
            var file = Path.Combine(snapshotDir, t.Table + ".csv");
            var columns = (await File.ReadLinesAsync(file, ct).FirstAsync(ct)).Split(',').Select(c => c.Trim('"')).ToList();
            var bad = columns.FirstOrDefault(c => !SafeIdentifier.IsMatch(c));
            if (bad is not null)
            {
                throw new InvalidOperationException($"Refusing bundle: unsafe column name '{bad}' in {t.Table}.csv.");
            }

            var header = columns.Select(c => "\"" + c + "\"");
            await using (var import = await conn.BeginTextImportAsync(
                $"COPY \"{schema}\".\"{t.Table}\" ({string.Join(",", header)}) FROM STDIN (FORMAT csv, HEADER true)", ct))
            {
                var buf = new char[81920];
                using var reader = new StreamReader(file);
                int n;
                while ((n = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    await import.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }

            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".\"{t.Table}\"", conn);
            var restored = (long)(await count.ExecuteScalarAsync(ct))!;
            var ok = restored == t.Rows;
            results.Add(new DrillTableResult(t.Table, t.Rows, restored, ok));
            if (!ok)
            {
                problems.Add($"{t.Table}: expected {t.Rows} rows, restored {restored}");
            }
        }

        // COPY wrote explicit ids, so every serial/identity sequence is still at 1. Without this the next insert
        // (ledger row, backup run, ...) would hit a duplicate key after a restore/import.
        if (schema == "public")
        {
            await using var seq = new NpgsqlCommand(ResetSequencesSql, conn);
            await seq.ExecuteNonQueryAsync(ct);
        }

        return results;
    }

    private const string ResetSequencesSql = """
        DO $$
        DECLARE r record;
        BEGIN
          FOR r IN
            SELECT c.table_name AS tbl, c.column_name AS col,
                   pg_get_serial_sequence(quote_ident(c.table_name), c.column_name) AS seq
            FROM information_schema.columns c
            WHERE c.table_schema = 'public'
          LOOP
            IF r.seq IS NOT NULL THEN
              EXECUTE format('SELECT setval(%L, COALESCE((SELECT max(%I) FROM %I), 0) + 1, false)', r.seq, r.col, r.tbl);
            END IF;
          END LOOP;
        END $$;
        """;

    internal static async Task MigrateAsync(string connectionString, string? targetMigration, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<FlowLedgerDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(typeof(FlowLedgerDbContext).Assembly.GetName().Name))
            .Options;
        await using var db = new FlowLedgerDbContext(options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(targetMigration, ct);
    }

    /// <summary>
    /// Migrates to the snapshot's own schema level. A snapshot taken before a table moved from runtime DDL into a migration (#154) holds
    /// a table its own migration level does not have yet, so when any snapshot table is missing the schema is brought up to date.
    /// </summary>
    internal static async Task MigrateForRestoreAsync(string connectionString, SnapshotManifest manifest, CancellationToken ct)
    {
        await MigrateAsync(connectionString, manifest.AppliedMigrations is { Count: > 0 } applied ? applied[^1] : null, ct);

        await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(connectionString, "restore-drill", ct);
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (var list = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public'", conn))
        await using (var r = await list.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                existing.Add(r.GetString(0));
            }
        }

        if (manifest.Tables.Any(t => !existing.Contains(t.Table)))
        {
            await MigrateAsync(connectionString, null, ct);
        }
    }
}
