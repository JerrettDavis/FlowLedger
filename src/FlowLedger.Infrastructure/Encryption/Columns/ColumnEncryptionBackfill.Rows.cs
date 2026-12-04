using Npgsql;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>Row, keyset and compare-and-swap helpers shared by the backfill passes; an owned table (no tenant column) reaches its tenant through its owner (issue #310).</summary>
internal sealed partial class ColumnEncryptionBackfill
{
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
}
