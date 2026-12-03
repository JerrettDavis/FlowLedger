using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence.Rls;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>Per column result of a backfill or verify pass.</summary>
/// <param name="Table">Database table.</param>
/// <param name="Column">Database column.</param>
/// <param name="Found">Rows seen holding plaintext (backfill) or plaintext remaining (verify).</param>
/// <param name="Encrypted">Rows rewritten as envelopes (backfill only; zero in a dry run).</param>
/// <param name="Skipped">Rows whose value changed under the backfill (a concurrent edit); the next run picks them up.</param>
/// <param name="Envelopes">Rows holding an envelope (verify only).</param>
/// <param name="Sampled">Envelopes decrypted by a verify pass.</param>
/// <param name="Failed">Sampled envelopes that did not authenticate.</param>
internal sealed record ColumnProgress(string Table, string Column, long Found, long Encrypted, long Skipped, long Envelopes, long Sampled, long Failed);

/// <summary>Per column result of a decrypt-all pass (the rollback of the backfill).</summary>
/// <param name="Table">Database table.</param>
/// <param name="Column">Database column.</param>
/// <param name="Found">Rows seen holding an envelope.</param>
/// <param name="Decrypted">Rows rewritten as plaintext (zero in a dry run).</param>
/// <param name="Skipped">Rows whose value changed under the run (a concurrent edit); the next run picks them up.</param>
/// <param name="Failed">Envelopes that did not authenticate (tampered, moved, or the tenant key is gone). They are left untouched and reported.</param>
/// <param name="Remaining">Envelopes still in the column when the pass ended (the number that must be zero before the flag goes off).</param>
internal sealed record ColumnDecryptProgress(string Table, string Column, long Found, long Decrypted, long Skipped, long Failed, long Remaining);

/// <summary>Per column result of a DEK-rotation re-encrypt pass. <paramref name="Remaining"/> is the number of envelopes of the tenant still under an older version.</summary>
internal sealed record ColumnReencryptProgress(string Table, string Column, long Found, long Rewritten, long Skipped, long Failed, long Remaining);

/// <summary>
/// ADR 0023 P4 online backfill and verify. Both talk to Postgres directly in the explicit unscoped mode (RLS-safe), never through the
/// application model. The backfill encrypts one catalog column at a time, per tenant under that tenant's DEK, in keyset-paged batches
/// ordered by (tenant, id). It is idempotent (a row already holding an envelope is never selected) and resumable (re-running simply
/// finds what is left), and every write is a compare-and-swap on the old plaintext, so a row edited by the application mid-run is left
/// alone for the next pass instead of being overwritten. A dry run reads and counts only: it never creates a key. Verify decrypts a
/// sample and counts the plaintext still left; it never encrypts, so it creates no key either.
/// </summary>
internal sealed class ColumnEncryptionBackfill(
    IReadOnlyList<NpgsqlDataSource> dataSources, IEnvelopeCipher cipher, IAuditLog? audit, TimeProvider clock, EncryptedColumnGroups activeGroups = EncryptedColumnGroups.Core)
{
    /// <summary>One database (sharding off).</summary>
    public ColumnEncryptionBackfill(NpgsqlDataSource dataSource, IEnvelopeCipher cipher, IAuditLog? audit, TimeProvider clock, EncryptedColumnGroups activeGroups = EncryptedColumnGroups.Core)
        : this([dataSource], cipher, audit, clock, activeGroups)
    {
    }

    public const int DefaultBatchSize = 500;
    public const int DefaultSampleSize = 50;

    /// <summary>
    /// Postgres regex for a full envelope (<c>e1:{version}:base64</c>), used by decrypt-all, its remaining count, the ciphertext guard and verify's envelope count. Narrower
    /// than the <c>e1:</c> prefix the backfill skips, so free text that merely starts with "e1:" is never mistaken for ciphertext.
    /// </summary>
    internal const string EnvelopeRegex = "^e1:[0-9]+:[A-Za-z0-9+/]+={0,2}$";

    /// <summary>DI factory: the shared data source, the envelope cipher and (when registered) the audit log.</summary>
    public static ColumnEncryptionBackfill Create(IServiceProvider services) => new(
        DataSourcesOf(services), services.GetRequiredService<IEnvelopeCipher>(), services.GetService<IAuditLog>(), services.GetRequiredService<TimeProvider>(),
        services.GetService<ColumnEncryptionSettings>()?.Groups ?? EncryptedColumnGroups.Core);

    /// <summary>ADR 0023 P5: every ledger shard's data source (just the one when sharding is off). Tenant rows live on their tenant's shard.</summary>
    private static IReadOnlyList<NpgsqlDataSource> DataSourcesOf(IServiceProvider services)
    {
        var shards = services.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>();
        return [.. shards.Names.Select(shards.DataSource)];
    }

    public async Task<IReadOnlyList<ColumnProgress>> RunAsync(bool dryRun, int batchSize = DefaultBatchSize, Guid? onlyTenant = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        var results = new List<ColumnProgress>();
        await RequireBlindFingerprintsAsync(ct);
        foreach (var column in EncryptedColumnCatalog.In(activeGroups))
        {
            var parts = new List<ColumnProgress>();
            foreach (var source in dataSources)
            {
                parts.Add(await BackfillColumnAsync(source, column, dryRun, batchSize, onlyTenant, ct));
            }

            results.Add(Sum(parts));
        }

        return results;
    }

    /// <summary>
    /// Counts the clear (unhashed) transaction fingerprints on every shard. Transaction text may only be encrypted while none remain: the clear
    /// fingerprint is <c>account|date|amount|DESCRIPTION</c> and would carry the very text the envelope hides.
    /// </summary>
    public async Task<long> ClearFingerprintsAsync(CancellationToken ct = default)
    {
        long total = 0; // both tables, every shard
        foreach (var source in dataSources)
        {
            await using var conn = await OpenAsync(source, ct);
            foreach (var table in new[] { "transactions", "merged_transactions" })
            {
                await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{table}\" WHERE tenant_id IS NOT NULL AND fingerprint IS NOT NULL AND fingerprint !~ '{BlindFingerprint.StoredPattern}'", conn);
                total += Convert.ToInt64(await count.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return total;
    }

    private async Task RequireBlindFingerprintsAsync(CancellationToken ct)
    {
        if ((activeGroups & EncryptedColumnGroups.TransactionText) != EncryptedColumnGroups.None && await ClearFingerprintsAsync(ct) is var clear and > 0)
        {
            throw new InvalidOperationException(
                $"{clear} clear transaction fingerprint(s) remain: transaction text cannot be encrypted until the blind fingerprint is complete. Run --fingerprint-backfill, then --fingerprint-verify --require-complete (exit 0).");
        }
    }

    public async Task<IReadOnlyList<ColumnProgress>> VerifyAsync(int sampleSize = DefaultSampleSize, Guid? onlyTenant = null, CancellationToken ct = default, bool allColumns = false, EncryptedColumnGroups? groups = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleSize, 1);
        var results = new List<ColumnProgress>();
        foreach (var column in allColumns ? EncryptedColumnCatalog.All : EncryptedColumnCatalog.In(groups ?? activeGroups))
        {
            var parts = new List<ColumnProgress>();
            foreach (var source in dataSources)
            {
                parts.Add(await VerifyColumnAsync(source, column, sampleSize, onlyTenant, ct));
            }

            results.Add(Sum(parts));
        }

        return results;
    }

    private static ColumnProgress Sum(List<ColumnProgress> parts) => parts.Count == 1
        ? parts[0]
        : new ColumnProgress(parts[0].Table, parts[0].Column, parts.Sum(p => p.Found), parts.Sum(p => p.Encrypted), parts.Sum(p => p.Skipped), parts.Sum(p => p.Envelopes), parts.Sum(p => p.Sampled), parts.Sum(p => p.Failed));

    private async Task<ColumnProgress> BackfillColumnAsync(NpgsqlDataSource dataSource, EncryptedColumn c, bool dryRun, int batchSize, Guid? onlyTenant, CancellationToken ct)
    {
        long found = 0, written = 0, skipped = 0;
        var cursor = Row.Start(c);
        await using var conn = await OpenAsync(dataSource, ct);
        while (true)
        {
            var page = new List<Row>();
            await using (var read = new NpgsqlCommand(
                $"SELECT {Select(c)} FROM {c.FromSql} " +
                $"WHERE {c.ColumnSql} IS NOT NULL AND {c.ColumnSql} <> '' AND {c.ColumnSql} NOT LIKE 'e1:%' AND {After(c)} " +
                $"AND (@only IS NULL OR {c.TenantSql} = @only /* tenant_id */) /* tenant_id: an owned table takes its owner's */ ORDER BY {Order(c)} LIMIT @n", conn))
            {
                BindAfter(read, c, cursor);
                read.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
                read.Parameters.AddWithValue("n", batchSize);
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    page.Add(Row.Read(reader));
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            found += page.Count;
            long batchWritten = 0;
            if (!dryRun)
            {
                foreach (var row in page)
                {
                    var sealedValue = cipher.Encrypt(row.Value, new EncryptionContext(row.Tenant, c.Table, c.Column, row.Key.ToString("D")));
                    if (await CompareAndSwapAsync(conn, c, row, sealedValue, ct))
                    {
                        batchWritten++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                written += batchWritten;
            }

            cursor = page[^1];
            if (!dryRun)
            {
                await RecordAsync("column-encryption.backfill", $"{c.Table}.{c.Column} batch={page.Count} encrypted={batchWritten} last={cursor.Tenant:D}/{cursor.Key:D}", cursor.Tenant, ct);
            }
        }

        return new ColumnProgress(c.Table, c.Column, found, written, skipped, 0, 0, 0);
    }

    /// <summary>One row of a catalog column: its tenant (the owner's for an owned table), the AAD row key, the stored value and the paging key (the row's own unique key; equal to the AAD key for a table with a tenant column).</summary>
    private readonly record struct Row(Guid Tenant, Guid Key, string Value, object Pk)
    {
        public static Row Start(EncryptedColumn c) => new(Guid.Empty, Guid.Empty, string.Empty, c.Owner is { ChildKeyIsGuid: false } ? (object)0 : Guid.Empty);

        public static Row Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetValue(3));
    }

    private static string PkSql(EncryptedColumn c) => c.Owner is { } o ? $"c.\"{o.ChildKeyColumn}\"" : c.KeySql;

    private static string Select(EncryptedColumn c) => $"{c.TenantSql}, {c.KeySql}, {c.ColumnSql}, {PkSql(c)}";

    /// <summary>Keyset predicate: (tenant, key) for a table with a tenant column, the row's own key for an owned one (the AAD key of a split is not unique).</summary>
    private static string After(EncryptedColumn c) => c.Owner is null ? $"({c.TenantSql}, {c.KeySql}) > (@t, @k)" : $"{PkSql(c)} > @p";

    private static string Order(EncryptedColumn c) => c.Owner is null ? $"{c.TenantSql}, {c.KeySql}" : PkSql(c);

    private static void BindAfter(NpgsqlCommand cmd, EncryptedColumn c, Row cursor)
    {
        if (c.Owner is null)
        {
            cmd.Parameters.AddWithValue("t", cursor.Tenant);
            cmd.Parameters.AddWithValue("k", cursor.Key);
        }
        else
        {
            cmd.Parameters.AddWithValue("p", cursor.Pk);
        }
    }

    /// <summary>UPDATE ... SET column = new WHERE the row is still the one that was read and still holds the old value (a row edited under the run is skipped).</summary>
    private static async Task<bool> CompareAndSwapAsync(NpgsqlConnection conn, EncryptedColumn c, Row row, string replacement, CancellationToken ct)
    {
        var match = c.Owner is { } o ? $"\"{o.ChildKeyColumn}\" = @p" : $"tenant_id = @t AND \"{c.KeyColumn}\" = @k";
        await using var update = new NpgsqlCommand($"UPDATE \"{c.Table}\" SET \"{c.Column}\" = @new WHERE {match} AND \"{c.Column}\" = @old", conn);
        update.Parameters.AddWithValue("new", replacement);
        update.Parameters.AddWithValue("old", row.Value);
        if (c.Owner is null)
        {
            update.Parameters.AddWithValue("t", row.Tenant);
            update.Parameters.AddWithValue("k", row.Key);
        }
        else
        {
            update.Parameters.AddWithValue("p", row.Pk);
        }

        return await update.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// The inverse of <see cref="RunAsync"/>: rewrites every envelope of the catalog columns as the plaintext it holds. Same shape as the
    /// backfill (online, keyset pages by (tenant, id), compare-and-swap on the envelope, idempotent because a plaintext row is never
    /// selected, resumable, one audit event per batch, RLS unscoped). It only ever calls <c>Decrypt</c>, which never creates a key, and an
    /// envelope that does not authenticate is left in place and counted, never overwritten. A dry run reads and counts only.
    /// </summary>
    public async Task<IReadOnlyList<ColumnDecryptProgress>> DecryptAllAsync(
        bool dryRun, int batchSize = DefaultBatchSize, Guid? onlyTenant = null, CancellationToken ct = default, EncryptedColumnGroups groups = EncryptedColumnGroups.All)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        var results = new List<ColumnDecryptProgress>();
        foreach (var column in EncryptedColumnCatalog.In(groups))
        {
            var parts = new List<ColumnDecryptProgress>();
            foreach (var source in dataSources)
            {
                parts.Add(await DecryptColumnAsync(source, column, dryRun, batchSize, onlyTenant, ct));
            }

            results.Add(parts.Count == 1
                ? parts[0]
                : new ColumnDecryptProgress(parts[0].Table, parts[0].Column, parts.Sum(p => p.Found), parts.Sum(p => p.Decrypted), parts.Sum(p => p.Skipped), parts.Sum(p => p.Failed), parts.Sum(p => p.Remaining)));
        }

        return results;
    }

    /// <summary>
    /// DEK rotation (ADR 0023 P6): rewrites every envelope of one tenant that is not under <paramref name="targetVersion"/> as an envelope under it.
    /// Same mechanics as the backfill (online, keyset pages by (tenant, id), compare-and-swap on the old envelope, idempotent because a row already at
    /// the target version is never selected, resumable, RLS unscoped, one audit event per batch) and it never exposes plaintext at rest: each value is
    /// opened and re-sealed in memory. Runs on every shard (the tenant's rows are on one; the others find nothing). An envelope that does not
    /// authenticate is left in place and counted. A dry run reads and counts only.
    /// </summary>
    public async Task<IReadOnlyList<ColumnReencryptProgress>> ReencryptAsync(Guid tenant, int targetVersion, bool dryRun, int batchSize = DefaultBatchSize, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetVersion, 1);
        var results = new List<ColumnReencryptProgress>();
        foreach (var column in EncryptedColumnCatalog.All)
        {
            var parts = new List<ColumnReencryptProgress>();
            foreach (var source in dataSources)
            {
                parts.Add(await ReencryptColumnAsync(source, column, tenant, targetVersion, dryRun, batchSize, ct));
            }

            results.Add(new ColumnReencryptProgress(
                column.Table, column.Column, parts.Sum(p => p.Found), parts.Sum(p => p.Rewritten), parts.Sum(p => p.Skipped), parts.Sum(p => p.Failed), parts.Sum(p => p.Remaining)));
        }

        return results;
    }

    private async Task<ColumnReencryptProgress> ReencryptColumnAsync(
        NpgsqlDataSource dataSource, EncryptedColumn c, Guid tenant, int targetVersion, bool dryRun, int batchSize, CancellationToken ct)
    {
        long found = 0, written = 0, skipped = 0, failed = 0;
        var cursor = Row.Start(c);
        var notTarget = $"{c.ColumnSql} NOT LIKE 'e1:{targetVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}:%'";
        await using var conn = await OpenAsync(dataSource, ct);
        while (true)
        {
            var page = new List<Row>();
            await using (var read = new NpgsqlCommand(
                $"SELECT {Select(c)} FROM {c.FromSql} WHERE {c.TenantSql} = @only /* tenant_id */ AND {c.ColumnSql} ~ '{EnvelopeRegex}' AND {notTarget} AND {PkSql(c)} > @p ORDER BY {PkSql(c)} LIMIT @n", conn))
            {
                read.Parameters.AddWithValue("only", tenant);
                read.Parameters.AddWithValue("p", cursor.Pk);
                read.Parameters.AddWithValue("n", batchSize);
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    page.Add(Row.Read(reader));
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            found += page.Count;
            long batchWritten = 0, batchFailed = 0;
            if (!dryRun)
            {
                foreach (var row in page)
                {
                    var context = new EncryptionContext(tenant, c.Table, c.Column, row.Key.ToString("D"));
                    string sealedValue;
                    try
                    {
                        sealedValue = cipher.Encrypt(cipher.Decrypt(row.Value, context), context);
                    }
                    catch (EnvelopeDecryptionException)
                    {
                        batchFailed++;
                        continue;
                    }

                    if (!sealedValue.StartsWith($"e1:{targetVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}:", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"The tenant's current data key is not version {targetVersion}; refusing to re-encrypt under it.");
                    }

                    if (await CompareAndSwapAsync(conn, c, row with { Tenant = tenant }, sealedValue, ct))
                    {
                        batchWritten++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                written += batchWritten;
                failed += batchFailed;
            }

            cursor = page[^1];
            if (!dryRun)
            {
                await RecordAsync("column-encryption.reencrypt", $"{c.Table}.{c.Column} batch={page.Count} rewritten={batchWritten} failed={batchFailed} target=v{targetVersion} last={cursor.Key:D}", tenant, ct);
            }
        }

        long remaining;
        await using (var count = new NpgsqlCommand(
            $"SELECT count(*) FROM {c.FromSql} WHERE {c.TenantSql} = @only /* tenant_id */ AND {c.ColumnSql} ~ '{EnvelopeRegex}' AND {notTarget}", conn))
        {
            count.Parameters.AddWithValue("only", tenant);
            remaining = Convert.ToInt64(await count.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        return new ColumnReencryptProgress(c.Table, c.Column, found, written, skipped, failed, remaining);
    }

    private async Task<ColumnDecryptProgress> DecryptColumnAsync(NpgsqlDataSource dataSource, EncryptedColumn c, bool dryRun, int batchSize, Guid? onlyTenant, CancellationToken ct)
    {
        long found = 0, written = 0, skipped = 0, failed = 0;
        var cursor = Row.Start(c);
        await using var conn = await OpenAsync(dataSource, ct);
        while (true)
        {
            var page = new List<Row>();
            await using (var read = new NpgsqlCommand(
                $"SELECT {Select(c)} FROM {c.FromSql} " +
                $"WHERE {c.ColumnSql} ~ '{EnvelopeRegex}' AND {After(c)} " +
                $"AND (@only IS NULL OR {c.TenantSql} = @only /* tenant_id */) ORDER BY {Order(c)} LIMIT @n", conn))
            {
                BindAfter(read, c, cursor);
                read.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
                read.Parameters.AddWithValue("n", batchSize);
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    page.Add(Row.Read(reader));
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            found += page.Count;
            long batchWritten = 0, batchFailed = 0;
            if (!dryRun)
            {
                foreach (var row in page)
                {
                    string plain;
                    try
                    {
                        plain = cipher.Decrypt(row.Value, new EncryptionContext(row.Tenant, c.Table, c.Column, row.Key.ToString("D")));
                    }
                    catch (EnvelopeDecryptionException)
                    {
                        batchFailed++;
                        continue;
                    }

                    if (await CompareAndSwapAsync(conn, c, row, plain, ct))
                    {
                        batchWritten++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                written += batchWritten;
                failed += batchFailed;
            }

            cursor = page[^1];
            if (!dryRun)
            {
                await RecordAsync("column-encryption.decrypt-all", $"{c.Table}.{c.Column} batch={page.Count} decrypted={batchWritten} failed={batchFailed} last={cursor.Tenant:D}/{cursor.Key:D}", cursor.Tenant, ct);
            }
        }

        long remaining;
        await using (var count = new NpgsqlCommand(
            $"SELECT count(*) FROM {c.FromSql} WHERE {c.ColumnSql} ~ '{EnvelopeRegex}' AND (@only IS NULL OR {c.TenantSql} = @only /* tenant_id */)", conn))
        {
            count.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
            remaining = Convert.ToInt64(await count.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        return new ColumnDecryptProgress(c.Table, c.Column, found, written, skipped, failed, remaining);
    }

    private async Task<ColumnProgress> VerifyColumnAsync(NpgsqlDataSource dataSource, EncryptedColumn c, int sampleSize, Guid? onlyTenant, CancellationToken ct)
    {
        await using var conn = await OpenAsync(dataSource, ct);
        long plaintext, envelopes;
        await using (var count = new NpgsqlCommand(
            $"SELECT count(*) FILTER (WHERE {c.ColumnSql} <> '' AND {c.ColumnSql} NOT LIKE 'e1:%'), count(*) FILTER (WHERE {c.ColumnSql} ~ '{EnvelopeRegex}') " +
            $"FROM {c.FromSql} WHERE {c.ColumnSql} IS NOT NULL AND (@only IS NULL OR {c.TenantSql} = @only /* tenant_id */)", conn))
        {
            count.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
            await using var reader = await count.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            (plaintext, envelopes) = (reader.GetInt64(0), reader.GetInt64(1));
        }

        long sampled = 0, failed = 0;
        await using var sample = new NpgsqlCommand(
            $"SELECT {Select(c)} FROM {c.FromSql} WHERE {c.ColumnSql} ~ '{EnvelopeRegex}' " +
            $"AND (@only IS NULL OR {c.TenantSql} = @only /* tenant_id */) ORDER BY random() LIMIT @n", conn);
        sample.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
        sample.Parameters.AddWithValue("n", sampleSize);
        var rows = new List<Row>();
        await using (var reader = await sample.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rows.Add(Row.Read(reader));
            }
        }

        foreach (var row in rows)
        {
            sampled++;
            try
            {
                _ = cipher.Decrypt(row.Value, new EncryptionContext(row.Tenant, c.Table, c.Column, row.Key.ToString("D")));
            }
            catch (EnvelopeDecryptionException)
            {
                failed++;
            }
        }

        return new ColumnProgress(c.Table, c.Column, plaintext, 0, 0, envelopes, sampled, failed);
    }

    private static async Task<NpgsqlConnection> OpenAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            await RlsSession.UnscopeAsync(conn, "column-encryption-backfill", ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private async Task RecordAsync(string action, string detail, Guid tenant, CancellationToken ct)
    {
        if (audit is not null)
        {
            await audit.AppendAsync(new AuditEvent(action, "system", tenant, detail, null, null, null, clock.GetUtcNow()), ct);
        }
    }
}
