using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Rls;
using Npgsql;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>The data half of <see cref="ShardMover"/>: table discovery, checksums, deletes and the connection plumbing. Protocol and state are in ShardMover.cs.</summary>
internal sealed partial class ShardMover
{
    // ── discovery ───────────────────────────────────────────────────────────

    internal sealed class Plan(
        IReadOnlyList<string> scoped, IReadOnlyDictionary<string, string> childFroms, IReadOnlyList<string> copyOrder, Guid tenant,
        IReadOnlyDictionary<string, List<string>> columns, IReadOnlyDictionary<string, (string Column, string Sequence)> serials)
    {
        public IReadOnlyList<string> Scoped { get; } = scoped;

        /// <summary>Owned child tables (no tenant column of their own), by the FROM clause that reaches the tenant's rows through the parent.</summary>
        public IReadOnlyDictionary<string, string> ChildSelects { get; } = childFroms;

        public IReadOnlyDictionary<string, List<string>> Columns { get; } = columns;

        /// <summary>Serial or identity key columns by table. Their values are surrogate numbers shared by every tenant on a shard, so a copy gets fresh ones from the target's sequence.</summary>
        public IReadOnlyDictionary<string, (string Column, string Sequence)> Serials { get; } = serials;

        /// <summary>Parents before children.</summary>
        public IReadOnlyList<string> CopyOrder { get; } = copyOrder;

        public Guid Tenant { get; } = tenant;

        public string Select(string table, string list = "t.*") =>
            $"SELECT {list} " + (ChildSelects.TryGetValue(table, out var child) ? child : $"FROM {Q(table)} t WHERE t.tenant_id = '{Tenant:D}'::uuid");

        /// <summary>What verification hashes: every column except a surrogate serial key (which is deliberately renumbered on the target).</summary>
        public string HashSelect(string table) =>
            Serials.TryGetValue(table, out var serial)
                ? Select(table, string.Join(", ", Columns[table].Where(c => c != serial.Column).Select(c => "t." + Q(c))))
                : Select(table);
    }

    internal static async Task<Plan> PlanAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid ledger, CancellationToken ct)
    {
        var all = new List<string>();
        await using (var cmd = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' ORDER BY 1", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                all.Add(r.GetString(0));
            }
        }

        var withTenant = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("SELECT table_name FROM information_schema.columns WHERE table_schema='public' AND column_name='tenant_id'", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                withTenant.Add(r.GetString(0));
            }
        }

        var edges = new List<(string Child, string Parent, string ChildCols, string ParentCols)>();
        await using (var cmd = new NpgsqlCommand(
            @"SELECT c.relname, p.relname,
                     (SELECT string_agg(quote_ident(a.attname), ',' ORDER BY k.ord) FROM unnest(con.conkey) WITH ORDINALITY k(attnum, ord) JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum),
                     (SELECT string_agg(quote_ident(a.attname), ',' ORDER BY k.ord) FROM unnest(con.confkey) WITH ORDINALITY k(attnum, ord) JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum)
              FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid JOIN pg_class p ON p.oid = con.confrelid JOIN pg_namespace n ON n.oid = c.relnamespace
              WHERE con.contype = 'f' AND n.nspname = 'public'", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                edges.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
            }
        }

        var scoped = all.Where(t => withTenant.Contains(t) && !HostWideEntities.Tables.ContainsKey(t) && !NeverCopy.Contains(t)).ToList();
        var children = new Dictionary<string, string>(StringComparer.Ordinal);
        var literal = $"'{ledger:D}'::uuid";
        var unclassified = new List<string>();
        foreach (var table in all.Where(t => !scoped.Contains(t) && !HostWideEntities.Tables.ContainsKey(t) && !NeverCopy.Contains(t)))
        {
            var edge = edges.FirstOrDefault(e => e.Child == table && scoped.Contains(e.Parent));
            if (edge == default)
            {
                unclassified.Add(table);
                continue;
            }

            var childCols = string.Join(", ", edge.ChildCols.Split(',').Select(c => "t." + c));
            var parentCols = string.Join(", ", edge.ParentCols.Split(',').Select(c => "p." + c));
            children[table] = $"FROM {Q(table)} t WHERE EXISTS (SELECT 1 FROM {Q(edge.Parent)} p WHERE ({parentCols}) = ({childCols}) AND p.tenant_id = {literal})";
        }

        if (unclassified.Count > 0)
        {
            // Fail closed: a table that is neither tenant-owned, a child of one, nor registered as host-wide could hold tenant data we would leave behind.
            throw new ShardMoveRefusedException($"Table(s) {string.Join(", ", unclassified)} are not classified (not tenant-owned, not an owned child, not in HostWideEntities); refusing to move a tenant without knowing where all its data is.");
        }

        var tables = scoped.Concat(children.Keys).ToList();
        var columns = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("SELECT table_name, column_name FROM information_schema.columns WHERE table_schema='public' ORDER BY table_name, ordinal_position", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                if (tables.Contains(name))
                {
                    if (!columns.TryGetValue(name, out var list))
                    {
                        columns[name] = list = [];
                    }

                    list.Add(r.GetString(1));
                }
            }
        }

        var serials = new Dictionary<string, (string Column, string Sequence)>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            await using var find = new NpgsqlCommand(
                "SELECT a.attname, pg_get_serial_sequence(format('%I.%I', 'public', c.relname), a.attname) FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace " +
                "WHERE n.nspname = 'public' AND c.relname = @t AND a.attnum > 0 AND NOT a.attisdropped AND pg_get_serial_sequence(format('%I.%I', 'public', c.relname), a.attname) IS NOT NULL", conn, tx);
            find.Parameters.AddWithValue("t", table);
            await using var r = await find.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sequence = r.GetString(1);
                if (!sequence.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '"') || serials.ContainsKey(table))
                {
                    throw new ShardMoveRefusedException($"Table {table} has an unexpected serial key shape; refusing to renumber it.");
                }

                serials[table] = (r.GetString(0), sequence);
            }
        }

        foreach (var (table, serial) in serials)
        {
            if (edges.Any(e => e.Parent == table && e.ParentCols.Split(',').Contains(serial.Column)))
            {
                throw new ShardMoveRefusedException($"Another table references the serial key {table}.{serial.Column}, so its values cannot be renumbered for the target; refusing to move.");
            }
        }

        var childrenFirst = TenantDataCatalog.OrderChildrenFirst(tables, edges.Select(e => (e.Child, e.Parent)));
        return new Plan(scoped, children, [.. childrenFirst.Reverse()], ledger, columns, serials);
    }

    private async Task<(IReadOnlyDictionary<string, long> Counts, Plan Plan)> DescribeAsync(string shard, Guid ledger, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var plan = await PlanAsync(conn, tx, ledger, ct);
        var checks = await ChecksAsync(conn, tx, plan, ct);
        return (checks.Where(kv => kv.Value.Rows > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Rows, StringComparer.Ordinal), plan);
    }

    private async Task<IReadOnlyDictionary<string, long>> CountRowsAsync(string shard, Guid ledger, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(shard, ledger, ct);
        return snapshot.Checks.Where(kv => kv.Value.Rows > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Rows, StringComparer.Ordinal);
    }

    private async Task<(Plan Plan, Dictionary<string, TableCheck> Checks)> SnapshotAsync(string shard, Guid ledger, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var plan = await PlanAsync(conn, tx, ledger, ct);
        return (plan, await ChecksAsync(conn, tx, plan, ct));
    }

    private async Task RequireSameSchemaAsync(string a, string b, CancellationToken ct)
    {
        var left = await AppliedMigrationsAsync(a, ct);
        var right = await AppliedMigrationsAsync(b, ct);
        if (!left.SequenceEqual(right, StringComparer.Ordinal))
        {
            throw new ShardMoveRefusedException($"Shards '{a}' and '{b}' are on different schema versions ({left.Count} vs {right.Count} migrations applied). Run --migrate first.");
        }
    }

    private async Task<List<string>> AppliedMigrationsAsync(string shard, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        var ids = new List<string>();
        await using var cmd = new NpgsqlCommand("SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY 1", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            ids.Add(r.GetString(0));
        }

        return ids;
    }

    // ── checksums ───────────────────────────────────────────────────────────

    private sealed record TableCheck(long Rows, string Hash);

    private static bool SameSnapshot(IReadOnlyDictionary<string, TableCheck> a, IReadOnlyDictionary<string, TableCheck> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other) && other == kv.Value);

    /// <summary>Row count and an order-independent hash of every row's text form, per table. Both sessions use the same TimeZone, DateStyle and float format, so the same data hashes the same on any server.</summary>
    private static async Task<Dictionary<string, TableCheck>> ChecksAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Plan plan, CancellationToken ct)
    {
        var result = new Dictionary<string, TableCheck>(StringComparer.Ordinal);
        foreach (var table in plan.CopyOrder)
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT count(*), COALESCE(sum(hashtextextended(q::text, 0)::numeric), 0)::text FROM ({plan.HashSelect(table)}) q", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            result[table] = new TableCheck(r.GetInt64(0), r.GetString(1));
        }

        return result;
    }

    /// <summary>The stored ciphertext of every encrypted column of the tenant, hashed in (AAD key, ciphertext) order (never by a serial id: a split's id is renumbered on the target). Equal on both sides means every envelope arrived byte for byte under the same (tenant, table, column, row id), i.e. the same AAD.</summary>
    private static async Task<List<string>> EncryptedChecksAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid ledger, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var c in EncryptedColumnCatalog.All)
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT count(*), COALESCE(md5(string_agg({c.ColumnSql}, '|' ORDER BY {c.KeySql}, {c.ColumnSql})), '') FROM {c.FromSql} WHERE {c.TenantSql} = '{ledger:D}'::uuid AND {c.ColumnSql} ~ '{ColumnEncryptionBackfill.EnvelopeRegex}'", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            result.Add($"{c.Table}.{c.Column}:{r.GetInt64(0)}:{r.GetString(1)}");
        }

        return result;
    }

    // ── writes ──────────────────────────────────────────────────────────────

    private async Task PurgeAsync(string shard, Guid ledger, CancellationToken ct)
    {
        await using var conn = await OpenAsync(shard, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var plan = await PlanAsync(conn, tx, ledger, ct);
        await DeleteAsync(conn, tx, plan, ledger, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task DeleteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Plan plan, Guid ledger, CancellationToken ct)
    {
        foreach (var table in plan.CopyOrder.Reverse())
        {
            var sql = plan.ChildSelects.ContainsKey(table)
                ? $"DELETE FROM {Q(table)} WHERE ctid IN ({plan.Select(table, "t.ctid")})"
                : $"DELETE FROM {Q(table)} WHERE tenant_id = '{ledger:D}'::uuid";
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Moves the staged rows into the real table. A serial key column (shared by every tenant of a shard, so the source's numbers could collide with
    /// other tenants' rows already on the target) gets a fresh value from the target's own sequence, in the source's order.
    /// </summary>
    private static string InsertFromStage(Plan plan, string table)
    {
        if (!plan.Serials.TryGetValue(table, out var serial))
        {
            return $"INSERT INTO {Q(table)} SELECT * FROM {Q("shardmove_stage_" + table)}";
        }

        var all = string.Join(", ", plan.Columns[table].Select(Q));
        var values = string.Join(", ", plan.Columns[table].Select(c => c == serial.Column ? $"nextval('{serial.Sequence}')" : Q(c)));
        return $"INSERT INTO {Q(table)} ({all}) SELECT {values} FROM {Q("shardmove_stage_" + table)} ORDER BY {Q(serial.Column)}";
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    /// <summary>A connection in the explicit RLS-unscoped mode with a fixed session format, so hashes of the same data match across servers.</summary>
    private async Task<NpgsqlConnection> OpenAsync(string shard, CancellationToken ct)
    {
        var conn = await shards.DataSource(shard).OpenConnectionAsync(ct);
        try
        {
            await RlsSession.UnscopeAsync(conn, "shard-move", ct);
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

    internal static string Q(string identifier) => TenantDataCatalog.Quote(identifier);

    private async Task RecordAsync(string action, string detail, CancellationToken ct)
    {
        if (audit is not null)
        {
            // No tenant id column value: tenant erasure removes a tenant's audit rows, and a record of a move should outlive that.
            await audit.AppendAsync(new AuditEvent(action, "operator-cli", null, detail, null, null, null, clock.GetUtcNow()), ct);
        }
    }
}
