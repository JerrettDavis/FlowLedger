using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>The data half of <see cref="TenantRekeyer"/>: what is where, the one shard transaction, and the host rows.</summary>
internal sealed partial class TenantRekeyer
{
    /// <summary>Tables whose secrets are SecretBox v2 values bound to (tenant, purpose, row id): table, secret column, row key column (null: one row per tenant), purpose.</summary>
    private static readonly (string Table, string Column, string? RowKey, string Purpose)[] SecretColumns =
    [
        ("home_assistant_settings", "webhook", null, EfHomeAssistantStore.Purpose),
        ("integrations", "secrets", "id", EfIntegrationStore.Purpose),
        ("provider_connections", "bridge_secrets", "id", FlowLedger.Infrastructure.SimpleFin.SimpleFinBridgeStore.Purpose),
    ];

    /// <summary>A table whose payload text embeds the tenant id (the event's own tenant id); pending messages must follow the tenant.</summary>
    private const string OutboxTable = "outbox_messages";

    private sealed record Described(
        IReadOnlyDictionary<string, long> SourceCounts, long SourceRows, long TargetRows, IReadOnlyDictionary<string, long> EncryptedColumns, int SecretRows, int HostRows, int KeyVersions);

    private sealed record ShardResult(
        IReadOnlyDictionary<string, long> Rows, string? PreDigest, string? PostDigest, int EncryptedValues, int SecretsResealed, int SecretsUnreadable, bool AlreadyMoved, string? Aborted);

    // ── what is where ───────────────────────────────────────────────────────

    private async Task<Described> DescribeAsync(string shard, Guid from, Guid to, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var planFrom = await ShardMover.PlanAsync(conn, tx, from, ct);
        var planTo = await ShardMover.PlanAsync(conn, tx, to, ct);
        var source = await ChecksAsync(conn, tx, planFrom, ct);
        var target = await ChecksAsync(conn, tx, planTo, ct);

        var encrypted = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var c in EncryptedColumnCatalog.All)
        {
            encrypted[$"{c.Table}.{c.Column}"] = await ScalarAsync(conn, tx,
                $"SELECT count(*) FROM {c.FromSql} WHERE {c.TenantSql} = @t AND {c.ColumnSql} ~ '{ColumnEncryptionBackfill.EnvelopeRegex}'", from, ct);
        }

        var secrets = 0;
        foreach (var (table, column, _, _) in SecretColumns)
        {
            if (planFrom.Scoped.Contains(table))
            {
                secrets += (int)await ScalarAsync(conn, tx, $"SELECT count(*) FROM {ShardMover.Q(table)} WHERE tenant_id = @t AND {ShardMover.Q(column)} IS NOT NULL", from, ct);
            }
        }

        var hostRows = 0;
        await using (var host = await OpenAsync(LedgerShards.Primary, ct))
        {
            foreach (var table in await HostTablesAsync(host, ct))
            {
                var col = table == "tenants" ? "id" : "tenant_id";
                await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {ShardMover.Q(table)} WHERE {col} = @t", host);
                cmd.Parameters.AddWithValue("t", from);
                hostRows += Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
        }

        return new Described(
            source.Where(kv => kv.Value.Rows > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Rows, StringComparer.Ordinal),
            source.Values.Sum(c => c.Rows), target.Values.Sum(c => c.Rows), encrypted, secrets, hostRows, keys?.VersionCount(from) ?? 0);
    }

    // ── the shard transaction ───────────────────────────────────────────────

    private async Task<ShardResult> RewriteShardAsync(string shard, Guid from, Guid to, bool allowUnreadableSecrets, RekeyHooks hooks, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await using (var defer = new NpgsqlCommand("SET CONSTRAINTS ALL DEFERRED", conn, tx))
            {
                await defer.ExecuteNonQueryAsync(ct);
            }

            var planFrom = await ShardMover.PlanAsync(conn, tx, from, ct);
            var planTo = await ShardMover.PlanAsync(conn, tx, to, ct);
            var before = await ChecksAsync(conn, tx, planFrom, ct);
            var rowsBefore = before.ToDictionary(kv => kv.Key, kv => kv.Value.Rows, StringComparer.Ordinal);
            var counts = rowsBefore.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            if (counts.Count == 0)
            {
                // A resumed run whose shard step already committed (or a tenant with no ledger rows): nothing to rewrite.
                await tx.RollbackAsync(CancellationToken.None);
                return new ShardResult(new Dictionary<string, long>(), null, null, 0, 0, 0, true, null);
            }

            var preEncrypted = await ResealColumnsAsync(conn, tx, from, to, ct);
            var preSecrets = await ResealSecretsAsync(conn, tx, planFrom, from, to, allowUnreadableSecrets, ct);

            foreach (var table in planFrom.Scoped)
            {
                await using var update = new NpgsqlCommand($"UPDATE {ShardMover.Q(table)} SET tenant_id = @to WHERE tenant_id = @from", conn, tx);
                update.Parameters.AddWithValue("to", to);
                update.Parameters.AddWithValue("from", from);
                await update.ExecuteNonQueryAsync(ct);
            }

            if (planTo.Scoped.Contains(OutboxTable))
            {
                // A pending event names its tenant in the payload; the dispatcher would run its handlers against the retired id.
                await using var outbox = new NpgsqlCommand($"UPDATE {ShardMover.Q(OutboxTable)} SET payload = replace(payload, @from, @to) WHERE tenant_id = @toId", conn, tx);
                outbox.Parameters.AddWithValue("from", from.ToString("D"));
                outbox.Parameters.AddWithValue("to", to.ToString("D"));
                outbox.Parameters.AddWithValue("toId", to);
                await outbox.ExecuteNonQueryAsync(ct);
            }

            if (hooks.AfterWrite is { } afterWrite)
            {
                await afterWrite(conn, tx);
            }

            // Verify before commit: nothing left under the old id, every table has the same rows (every column except tenant_id and the re-sealed ones hashed), and every
            // re-sealed value opens under the NEW context to the same plaintext.
            var left = await ChecksAsync(conn, tx, planFrom, ct);
            var after = await ChecksAsync(conn, tx, planTo, ct);
            var problems = new List<string>();
            foreach (var (table, check) in left.Where(kv => kv.Value.Rows > 0))
            {
                problems.Add($"{table}: {check.Rows} row(s) still under the old id");
            }

            foreach (var (table, check) in before)
            {
                if (!after.TryGetValue(table, out var now) || now != check)
                {
                    problems.Add($"{table}: rows or content differ after the rewrite");
                }
            }

            var postEncrypted = await ReadEncryptedAsync(conn, tx, to, ct);
            var postSecrets = await ReadSecretsAsync(conn, tx, planTo, to, ct);
            if (!preEncrypted.Digests.SequenceEqual(postEncrypted.Digests))
            {
                problems.Add("re-sealed column values do not open to the same plaintext under the new id");
            }

            if (!preSecrets.Digests.SequenceEqual(postSecrets.Digests))
            {
                problems.Add("re-sealed secrets do not open to the same plaintext under the new id");
            }

            if (problems.Count > 0)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return new ShardResult(counts, null, null, 0, 0, 0, false, "Verification failed and the shard was rolled back (the tenant is unfenced and unchanged): " + string.Join("; ", problems) + ".");
            }

            await tx.CommitAsync(ct);
            return new ShardResult(
                counts, Digest(before.Select(kv => $"{kv.Key}:{kv.Value.Rows}:{kv.Value.Hash}")), Digest(after.Select(kv => $"{kv.Key}:{kv.Value.Rows}:{kv.Value.Hash}")),
                preEncrypted.Count, preSecrets.Count, preSecrets.Unreadable, false, null);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private sealed record Resealed(int Count, int Unreadable, IReadOnlyList<string> Digests);

    /// <summary>Opens every envelope of the tenant under its old context and seals it under the new one (compare-and-swap), returning a plaintext digest per column.</summary>
    private async Task<Resealed> ResealColumnsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid from, Guid to, CancellationToken ct)
    {
        var digests = new List<string>();
        var total = 0;
        foreach (var c in EncryptedColumnCatalog.All)
        {
            var rows = await ReadColumnAsync(conn, tx, c, from, ct);
            if (rows.Count > 0 && cipher is null)
            {
                throw new RekeyRefusedException("The tenant holds encrypted values but column encryption is not available in this process.");
            }

            var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var row in rows)
            {
                string plain;
                try
                {
                    plain = cipher!.Decrypt(row.Value, new EncryptionContext(from, c.Table, c.Column, row.Key.ToString("D")));
                }
                catch (EnvelopeDecryptionException ex)
                {
                    throw new RekeyRefusedException($"{c.Table}.{c.Column} holds a value that does not open under the tenant's current id ({ex.Message}); run --column-encryption-verify first. Nothing was changed.");
                }

                var sealedValue = cipher.Encrypt(plain, new EncryptionContext(to, c.Table, c.Column, row.Key.ToString("D")));
                var match = c.Owner is { } o ? $"\"{o.ChildKeyColumn}\" = @p" : $"tenant_id = @from AND \"{c.KeyColumn}\" = @k";
                await using var update = new NpgsqlCommand($"UPDATE \"{c.Table}\" SET \"{c.Column}\" = @new WHERE {match} AND \"{c.Column}\" = @old", conn, tx);
                update.Parameters.AddWithValue("new", sealedValue);
                update.Parameters.AddWithValue("old", row.Value);
                if (c.Owner is null)
                {
                    update.Parameters.AddWithValue("from", from);
                    update.Parameters.AddWithValue("k", row.Key);
                }
                else
                {
                    update.Parameters.AddWithValue("p", row.Pk);
                }

                if (await update.ExecuteNonQueryAsync(ct) != 1)
                {
                    throw new InvalidOperationException($"{c.Table}.{c.Column} changed under the re-key (a write got through the fence); rolled back.");
                }

                hash.AppendData(Encoding.UTF8.GetBytes(row.Key.ToString("D") + "\n" + plain + "\n"));
                total++;
            }

            digests.Add($"{c.Table}.{c.Column}:{rows.Count}:{Convert.ToHexString(hash.GetHashAndReset())}");
        }

        return new Resealed(total, 0, digests);
    }

    /// <summary>The same digests, computed from what is stored under <paramref name="tenant"/> after the rewrite (opens each envelope under that id).</summary>
    private async Task<Resealed> ReadEncryptedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        var digests = new List<string>();
        foreach (var c in EncryptedColumnCatalog.All)
        {
            var rows = await ReadColumnAsync(conn, tx, c, tenant, ct);
            var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var row in rows)
            {
                string plain;
                try
                {
                    plain = cipher!.Decrypt(row.Value, new EncryptionContext(tenant, c.Table, c.Column, row.Key.ToString("D")));
                }
                catch (EnvelopeDecryptionException)
                {
                    plain = "<unreadable>";
                }

                hash.AppendData(Encoding.UTF8.GetBytes(row.Key.ToString("D") + "\n" + plain + "\n"));
            }

            digests.Add($"{c.Table}.{c.Column}:{rows.Count}:{Convert.ToHexString(hash.GetHashAndReset())}");
        }

        return new Resealed(0, 0, digests);
    }

    private sealed record ColumnRow(Guid Key, string Value, object Pk);

    private static async Task<List<ColumnRow>> ReadColumnAsync(NpgsqlConnection conn, NpgsqlTransaction tx, EncryptedColumn c, Guid tenant, CancellationToken ct)
    {
        var pk = c.Owner is { } o ? $"c.\"{o.ChildKeyColumn}\"" : c.KeySql;
        var rows = new List<ColumnRow>();
        await using var cmd = new NpgsqlCommand(
            $"SELECT {c.KeySql}, {c.ColumnSql}, {pk} FROM {c.FromSql} WHERE {c.TenantSql} = @t AND {c.ColumnSql} ~ '{ColumnEncryptionBackfill.EnvelopeRegex}' ORDER BY {pk}", conn, tx);
        cmd.Parameters.AddWithValue("t", tenant);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            rows.Add(new ColumnRow(r.GetGuid(0), r.GetString(1), r.GetValue(2)));
        }

        return rows;
    }

    /// <summary>SecretBox v2 values (Home Assistant webhook, integration credentials) bind (tenant, purpose, row id): open under the old binding, seal under the new one.</summary>
    private async Task<Resealed> ResealSecretsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, ShardMover.Plan plan, Guid from, Guid to, bool allowUnreadable, CancellationToken ct)
    {
        var digests = new List<string>();
        int count = 0, unreadable = 0;
        foreach (var (table, column, rowKey, purpose) in SecretColumns.Where(s => plan.Scoped.Contains(s.Table)))
        {
            var rows = await ReadSecretRowsAsync(conn, tx, table, column, rowKey, from, ct);
            if (rows.Count > 0 && !secretsRing.CanSeal)
            {
                throw new RekeyRefusedException($"{table} holds sealed secrets but no Secrets:EncryptionKey is configured here, so they cannot be re-sealed. Nothing was changed.");
            }

            var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var opened = 0;
            foreach (var (row, stored, provider) in rows)
            {
                var binding = provider.StartsWith("QuickBooks-", StringComparison.Ordinal) ? QuickBooks.QuickBooksConnection.Purpose : purpose;
                var plain = SecretBox.Open(stored, secretsRing, SecretBox.Aad(from, binding, row));
                if (plain is null)
                {
                    if (!allowUnreadable)
                    {
                        throw new RekeyRefusedException($"A secret in {table} does not open with the configured Secrets:EncryptionKey (a wrong or missing key looks exactly like this), and re-keying would leave it bound to the old id for good. Fix the key, or pass --allow-unreadable-secrets if it was already unreadable. Nothing was changed.");
                    }

                    unreadable++;
                    continue;
                }

                var sealedValue = SecretBox.SealV2(plain, secretsRing, SecretBox.Aad(to, binding, row));
                var sql = rowKey is null
                    ? $"UPDATE {ShardMover.Q(table)} SET {ShardMover.Q(column)} = @new WHERE tenant_id = @t AND {ShardMover.Q(column)} = @old"
                    : $"UPDATE {ShardMover.Q(table)} SET {ShardMover.Q(column)} = @new WHERE tenant_id = @t AND {ShardMover.Q(rowKey)} = @r AND {ShardMover.Q(column)} = @old";
                await using var update = new NpgsqlCommand(sql, conn, tx);
                update.Parameters.AddWithValue("new", sealedValue);
                update.Parameters.AddWithValue("old", stored);
                update.Parameters.AddWithValue("t", from);
                if (rowKey is not null)
                {
                    update.Parameters.AddWithValue("r", row!.Value);
                }

                if (await update.ExecuteNonQueryAsync(ct) != 1)
                {
                    throw new InvalidOperationException($"{table} changed under the re-key (a write got through the fence); rolled back.");
                }

                hash.AppendData(Encoding.UTF8.GetBytes((row?.ToString("D") ?? "-") + "\n" + plain + "\n"));
                count++;
                opened++;
            }

            digests.Add($"{table}.{column}:{opened}:{Convert.ToHexString(hash.GetHashAndReset())}");
        }

        return new Resealed(count, unreadable, digests);
    }

    private async Task<Resealed> ReadSecretsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, ShardMover.Plan plan, Guid tenant, CancellationToken ct)
    {
        var digests = new List<string>();
        foreach (var (table, column, rowKey, purpose) in SecretColumns.Where(s => plan.Scoped.Contains(s.Table)))
        {
            var rows = await ReadSecretRowsAsync(conn, tx, table, column, rowKey, tenant, ct);
            var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var opened = 0;
            foreach (var (row, stored, provider) in rows)
            {
                var binding = provider.StartsWith("QuickBooks-", StringComparison.Ordinal) ? QuickBooks.QuickBooksConnection.Purpose : purpose;
                var plain = SecretBox.Open(stored, secretsRing, SecretBox.Aad(tenant, binding, row));
                if (plain is null)
                {
                    continue; // unreadable before the change too (counted there)
                }

                hash.AppendData(Encoding.UTF8.GetBytes((row?.ToString("D") ?? "-") + "\n" + plain + "\n"));
                opened++;
            }

            digests.Add($"{table}.{column}:{opened}:{Convert.ToHexString(hash.GetHashAndReset())}");
        }

        return new Resealed(0, 0, digests);
    }

    private static async Task<List<(Guid? Row, string Stored, string Provider)>> ReadSecretRowsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string table, string column, string? rowKey, Guid tenant, CancellationToken ct)
    {
        var rows = new List<(Guid?, string, string)>();
        var provider = table == "provider_connections" ? "provider_name" : "NULL::text";
        var order = rowKey is null ? ShardMover.Q(column) : ShardMover.Q(rowKey);
        await using var cmd = new NpgsqlCommand(
            $"SELECT {(rowKey is null ? "NULL::uuid" : ShardMover.Q(rowKey))}, {ShardMover.Q(column)}, {provider} FROM {ShardMover.Q(table)} WHERE tenant_id = @t AND {ShardMover.Q(column)} IS NOT NULL ORDER BY {order}", conn, tx);
        cmd.Parameters.AddWithValue("t", tenant);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            rows.Add((r.IsDBNull(0) ? null : r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? string.Empty : r.GetString(2)));
        }

        return rows;
    }

    // ── host rows (primary) ─────────────────────────────────────────────────

    private async Task<int> RewriteHostAsync(Guid from, Guid to, CancellationToken ct)
    {
        await using var conn = await OpenAsync(LedgerShards.Primary, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await using (var defer = new NpgsqlCommand("SET CONSTRAINTS ALL DEFERRED", conn, tx))
            {
                await defer.ExecuteNonQueryAsync(ct);
            }

            var total = 0;
            var tables = await HostTablesAsync(conn, ct);
            if (tables.Contains("tenants"))
            {
                await using var clash = new NpgsqlCommand("SELECT count(*) FROM tenants WHERE id = @to", conn, tx);
                clash.Parameters.AddWithValue("to", to);
                if (Convert.ToInt64(await clash.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
                {
                    throw new RekeyRefusedException("The tenant registry already has a row under the target id. Refusing to merge.");
                }
            }

            foreach (var table in tables)
            {
                var column = table == "tenants" ? "id" : "tenant_id";
                await using var update = new NpgsqlCommand($"UPDATE {ShardMover.Q(table)} SET {column} = @to WHERE {column} = @from", conn, tx);
                update.Parameters.AddWithValue("to", to);
                update.Parameters.AddWithValue("from", from);
                total += await update.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return total;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>The host-wide tables that carry a tenant id: the registry (<c>tenants.id</c>) and every other host-wide table with a <c>tenant_id</c> column (logins, link codes, audit).</summary>
    private static async Task<List<string>> HostTablesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var found = new List<string>();
        await using var cmd = new NpgsqlCommand(
            "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'public' AND ((column_name = 'tenant_id') OR (table_name = 'tenants' AND column_name = 'id'))", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var table = r.GetString(0);
            if (HostWideEntities.Tables.ContainsKey(table))
            {
                found.Add(table);
            }
        }

        return found;
    }
}
