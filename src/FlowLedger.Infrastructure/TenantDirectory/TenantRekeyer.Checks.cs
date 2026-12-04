using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence.Rls;
using FlowLedger.Infrastructure.Sharding;
using Npgsql;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>Row hashes and connection plumbing of <see cref="TenantRekeyer"/>.</summary>
internal sealed partial class TenantRekeyer
{
    // ── checksums ───────────────────────────────────────────────────────────

    private sealed record TableCheck(long Rows, string Hash);

    /// <summary>Row count and an order-independent hash per table of every column except <c>tenant_id</c> and the columns this operation re-seals or rewrites.</summary>
    private static async Task<Dictionary<string, TableCheck>> ChecksAsync(NpgsqlConnection conn, NpgsqlTransaction tx, ShardMover.Plan plan, CancellationToken ct)
    {
        var result = new Dictionary<string, TableCheck>(StringComparer.Ordinal);
        foreach (var table in plan.CopyOrder)
        {
            var skipped = new HashSet<string>(StringComparer.Ordinal) { "tenant_id" };
            foreach (var c in EncryptedColumnCatalog.All.Where(c => c.Table == table))
            {
                skipped.Add(c.Column);
            }

            foreach (var (t, column, _, _) in SecretColumns.Where(s => s.Table == table))
            {
                skipped.Add(column);
            }

            if (table == OutboxTable)
            {
                skipped.Add("payload");
            }

            var list = string.Join(", ", plan.Columns[table].Where(c => !skipped.Contains(c)).Select(c => "t." + ShardMover.Q(c)));
            await using var cmd = new NpgsqlCommand(
                $"SELECT count(*), COALESCE(sum(hashtextextended(q::text, 0)::numeric), 0)::text FROM ({plan.Select(table, list)}) q", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            result[table] = new TableCheck(r.GetInt64(0), r.GetString(1));
        }

        return result;
    }

    private static string Digest(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines.OrderBy(l => l, StringComparer.Ordinal)))));

    private static async Task<long> ScalarAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, Guid tenant, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("t", tenant);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>A connection in the explicit RLS-unscoped mode with a fixed session format, so the hashes before and after are comparable.</summary>
    private async Task<NpgsqlConnection> OpenAsync(string shard, CancellationToken ct)
    {
        var conn = await shards.DataSource(shard).OpenConnectionAsync(ct);
        try
        {
            await RlsSession.UnscopeAsync(conn, "tenant-rekey", ct);
            await using var set = new NpgsqlCommand("SET TimeZone = 'UTC'; SET DateStyle = 'ISO, MDY'; SET extra_float_digits = 3; SET statement_timeout = 0", conn);
            await set.ExecuteNonQueryAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }
}
