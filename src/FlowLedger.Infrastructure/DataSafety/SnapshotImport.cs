using System.IO.Compression;
using System.Text.Json;
using Npgsql;

namespace FlowLedger.Infrastructure.DataSafety;

/// <summary>
/// Export/import of ALL user data as a portable zip (one CSV per table plus manifest.json with hashes and row counts).
/// Export is just a verified snapshot, zipped. Import (disaster recovery / moving machines) is deliberately
/// restricted to an EMPTY database so it can never overwrite or merge into existing data.
/// </summary>
public static class SnapshotImport
{
    // Never imported: schema history (migrations rebuild it) and the environment marker (owned by the startup guard).
    private static readonly string[] NotImported = ["__EFMigrationsHistory", "system_settings"];

    /// <param name="tenantId">Null exports every tenant (disaster recovery); a tenant id exports only that tenant's rows (#139).</param>
    public static Task<string> ExportZipAsync(string connectionString, string workDir, CancellationToken ct = default, Guid? tenantId = null)
        => ExportScopedZipAsync(connectionString, workDir, tenantId, decryptor: null, ct);

    /// <summary>Same as <see cref="ExportZipAsync"/>, and with a decryptor a tenant export carries the encrypted columns as plaintext (ADR 0023 P4).</summary>
    internal static async Task<string> ExportScopedZipAsync(
        string connectionString, string workDir, Guid? tenantId, FlowLedger.Infrastructure.Encryption.Columns.ColumnExportDecryptor? decryptor, CancellationToken ct = default)
    {
        var (dir, _) = await new DatabaseSnapshotService(connectionString).CreateAsync(workDir, "export", tenantId is null ? "export" : "export-tenant", ct, tenantId, decryptor);
        var zip = dir + ".zip";
        ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
        Directory.Delete(dir, recursive: true); // only the zip remains; no loose unencrypted CSV copy is left behind
        return zip;
    }

    /// <summary>
    /// A sharded tenant's export (#337): the tenant's ledger rows live on its own shard, while host-wide rows that carry its tenant id (login, link codes,
    /// audit) live on primary. Both are exported tenant-scoped and merged into ONE bundle: a table empty on one side takes the other side's file, a table
    /// with rows on both gets the host rows appended (exact duplicates dropped). The manifest hashes are recomputed and the bundle re-verified.
    /// </summary>
    internal static async Task<string> ExportTenantAcrossShardsAsync(
        string shardConnectionString, string hostConnectionString, string workDir, Guid tenantId,
        FlowLedger.Infrastructure.Encryption.Columns.ColumnExportDecryptor? decryptor, CancellationToken ct = default)
    {
        var (dir, manifest) = await new DatabaseSnapshotService(shardConnectionString).CreateAsync(workDir, "export", "export-tenant", ct, tenantId, decryptor);
        var (hostDir, hostManifest) = await new DatabaseSnapshotService(hostConnectionString).CreateAsync(workDir, "export", "export-tenant-host", ct, tenantId, decryptor);
        try
        {
            var tables = manifest.Tables.ToDictionary(t => t.Table, StringComparer.Ordinal);
            foreach (var host in hostManifest.Tables.Where(t => t.Rows > 0))
            {
                var target = DatabaseSnapshotService.TableCsvPath(dir, host.Table);
                var source = DatabaseSnapshotService.TableCsvPath(hostDir, host.Table);
                if (!tables.TryGetValue(host.Table, out var existing) || existing.Rows == 0)
                {
                    File.Copy(source, target, overwrite: true);
                }
                else
                {
                    var seen = (await ReadRecordsAsync(target, ct)).Skip(1).ToHashSet(StringComparer.Ordinal);
                    var extra = (await ReadRecordsAsync(source, ct)).Skip(1).Where(r => !seen.Contains(r)).ToList();
                    if (extra.Count == 0)
                    {
                        continue;
                    }

                    await File.AppendAllTextAsync(target, string.Concat(extra.Select(r => r + "\n")), new System.Text.UTF8Encoding(false), ct);
                }

                var (rows, sha, bytes) = await DatabaseSnapshotService.InspectAsync(target, ct);
                tables[host.Table] = new SnapshotTable(host.Table, rows, sha, bytes);
            }

            var merged = manifest with { Tables = [.. tables.Values.OrderBy(t => t.Table, StringComparer.Ordinal)] };
            await DatabaseSnapshotService.WriteManifestAsync(dir, merged, ct);
            var check = await DatabaseSnapshotService.VerifyAsync(dir, ct);
            if (!check.Ok)
            {
                throw new InvalidOperationException("Merged tenant export failed verification: " + string.Join("; ", check.Problems));
            }
        }
        finally
        {
            Directory.Delete(hostDir, recursive: true);
        }

        var zip = dir + ".zip";
        ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
        Directory.Delete(dir, recursive: true);
        return zip;
    }

    /// <summary>The raw text of each CSV record (header first, quote-aware so a newline inside a quoted field stays in its record), without the line terminator.</summary>
    private static async Task<List<string>> ReadRecordsAsync(string file, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(file, ct);
        var records = new List<string>();
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (text[i] == '\n' && !inQuotes)
            {
                records.Add(text[start..i].TrimEnd('\r'));
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            records.Add(text[start..].TrimEnd('\r'));
        }

        return records;
    }

    private const long MaxUncompressedBytes = 8L * 1024 * 1024 * 1024;

    public static async Task<RestoreDrillResult> ImportZipAsync(
        string targetConnectionString, Stream zip, string workDir, CancellationToken ct = default,
        long maxUncompressedBytes = MaxUncompressedBytes)
    {
        var dir = Path.Combine(workDir, "import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true))
            {
                // Zip-bomb guard, part 1: refuse bundles whose DECLARED uncompressed size is implausible. Declared sizes are
                // attacker-controlled, so part 2 (ExtractBounded) counts the bytes actually written.
                if (archive.Entries.Sum(x => x.Length) > maxUncompressedBytes)
                {
                    return Fail($"Bundle expands to more than {maxUncompressedBytes:N0} bytes; refusing to extract it.");
                }

                long written = 0;

                foreach (var entry in archive.Entries)
                {
                    // Flat bundle only; reject anything with a path (zip-slip).
                    if (entry.FullName.Contains('/') || entry.FullName.Contains('\\') || entry.FullName.Contains(".."))
                    {
                        return Fail("Bundle contains an unexpected path: " + entry.FullName);
                    }

                    try
                    {
                        ExtractBounded(entry, dir, ref written, maxUncompressedBytes);
                    }
                    catch (InvalidDataException ex)
                    {
                        return Fail(ex.Message);
                    }
                }
            }

            var verify = await DatabaseSnapshotService.VerifyAsync(dir, ct);
            if (!verify.Ok)
            {
                return new RestoreDrillResult(false, "", false, [], verify.Problems);
            }

            var manifest = JsonSerializer.Deserialize<SnapshotManifest>(
                await File.ReadAllTextAsync(Path.Combine(dir, DatabaseSnapshotService.ManifestFileName), ct))!;

            if (manifest.TenantId is not null)
            {
                return Fail("This bundle is a single-tenant export: it is for portability and review, not for restoring a database. Use a full export.");
            }

            // Safety: only an empty database may receive an import.
            var existing = await UserRowCountAsync(targetConnectionString, ct);
            if (existing > 0)
            {
                return Fail($"Refusing to import: the target database already contains {existing} rows. Import is only allowed into an empty database.");
            }

            await SnapshotRestoreDrill.MigrateForRestoreAsync(targetConnectionString, manifest, ct);

            var problems = new List<string>();
            var toLoad = manifest with { Tables = manifest.Tables.Where(t => !NotImported.Contains(t.Table)).ToList() };
            var results = await SnapshotRestoreDrill.LoadTablesAsync(targetConnectionString, dir, toLoad, problems, ct);

            // Bring the schema forward to the current model.
            await SnapshotRestoreDrill.MigrateAsync(targetConnectionString, null, ct);

            // The household tenant id is the one host-wide setting that belongs to the DATA: the imported rows and login mappings live under the
            // source's id, and a fresh OIDC target may already have generated its own on a first start. Carry the source's id over (api and worker
            // must restart afterwards: the running processes publish the old value from memory).
            if (manifest.Tables.Any(t => t.Table == "system_settings"))
            {
                await RestoreHouseholdTenantIdAsync(targetConnectionString, dir, ct);
            }

            return new RestoreDrillResult(problems.Count == 0, "", false, results, problems);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // best effort temp cleanup
            }
        }

        static RestoreDrillResult Fail(string why) => new(false, "", false, [], [why]);
    }

    /// <summary>Upserts only the <c>household_tenant_id</c> row of the bundle's <c>system_settings.csv</c>; every other setting stays the target's own.</summary>
    internal static async Task RestoreHouseholdTenantIdAsync(string connectionString, string snapshotDir, CancellationToken ct)
    {
        var file = Path.Combine(snapshotDir, "system_settings.csv");
        if (!File.Exists(file))
        {
            return;
        }

        var columns = (await File.ReadLinesAsync(file, ct).FirstAsync(ct)).Split(',').Select(c => c.Trim('"')).ToList();
        if (!columns.Contains("key") || !columns.Contains("value") || columns.Any(c => !System.Text.RegularExpressions.Regex.IsMatch(c, "^[A-Za-z_][A-Za-z0-9_]{0,62}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))))
        {
            return; // an unexpected shape is not worth failing a restore for; the setting stays what the target had
        }

        await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(connectionString, "snapshot-import", ct);
        await using (var temp = new NpgsqlCommand("CREATE TEMP TABLE import_system_settings (LIKE system_settings)", conn))
        {
            await temp.ExecuteNonQueryAsync(ct);
        }

        var header = string.Join(",", columns.Select(c => "\"" + c + "\""));
        await using (var copy = await conn.BeginTextImportAsync($"COPY import_system_settings ({header}) FROM STDIN (FORMAT csv, HEADER true)", ct))
        using (var reader = new StreamReader(file))
        {
            await copy.WriteAsync(await reader.ReadToEndAsync(ct));
        }

        await using var upsert = new NpgsqlCommand(
            "INSERT INTO system_settings (key, value) SELECT key, value FROM import_system_settings WHERE key = 'household_tenant_id' " +
            "ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, updated_utc = now()", conn);
        await upsert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Extracts one entry, counting the bytes actually written (shared across entries via <paramref name="totalWritten"/>)
    /// and aborting as soon as <paramref name="maxTotalBytes"/> is exceeded, whatever the archive claims about its sizes.</summary>
    internal static void ExtractBounded(ZipArchiveEntry entry, string directory, ref long totalWritten, long maxTotalBytes)
    {
        // Resolve against the trusted extraction directory and refuse anything that lands outside it (zip-slip).
        var root = Path.GetFullPath(directory);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        var full = Path.GetFullPath(Path.Combine(root, entry.Name));
        if (entry.Name.Length == 0 || !full.StartsWith(root, StringComparison.Ordinal) || Path.GetDirectoryName(full) + Path.DirectorySeparatorChar != root)
        {
            throw new InvalidDataException("Bundle contains an unexpected entry name.");
        }

        using var source = entry.Open();
        using var target = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalWritten += read;
            if (totalWritten > maxTotalBytes)
            {
                throw new InvalidDataException($"Bundle expands to more than {maxTotalBytes:N0} bytes while extracting; refusing to continue.");
            }

            target.Write(buffer, 0, read);
        }
    }

    /// <summary>Rows across every data table (ignoring bookkeeping tables); a freshly migrated database has none.</summary>
    private static async Task<long> UserRowCountAsync(string connectionString, CancellationToken ct)
    {
        var ignore = new[] { "__EFMigrationsHistory", "system_settings", "backup_runs", "provider_api_calls" };
        await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(connectionString, "snapshot-import", ct);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE'", conn))
        await using (var r = await list.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                tables.Add(r.GetString(0));
            }
        }

        long total = 0;
        foreach (var table in tables.Where(t => !ignore.Contains(t)))
        {
            await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\"", conn);
            total += (long)(await cmd.ExecuteScalarAsync(ct))!;
        }

        return total;
    }
}
