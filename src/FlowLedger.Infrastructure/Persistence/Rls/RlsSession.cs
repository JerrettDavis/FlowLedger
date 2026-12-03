using System.Data.Common;
using System.Diagnostics.Metrics;
using Npgsql;

namespace FlowLedger.Infrastructure.Persistence.Rls;

/// <summary>
/// Sets the row-level-security session settings on an open connection and owns the audit counters. Settings are session scoped
/// (<c>is_local = false</c>) so they hold across the transactions of one open connection, and Npgsql resets them when the connection
/// returns to the pool (<c>RESET ALL</c>, because we never set <c>No Reset On Close</c>); the pooling test proves a leased connection
/// never inherits the previous tenant.
/// </summary>
internal static class RlsSession
{
    internal static readonly Meter Meter = new("FlowLedger.TenantProtection");
    private static readonly Counter<long> ScopedConnections = Meter.CreateCounter<long>("flowledger.rls.scoped_connections");
    private static readonly Counter<long> UnscopedConnections = Meter.CreateCounter<long>("flowledger.rls.unscoped_connections");

    private const string Sql = "SELECT set_config('app.tenant_id', @tenant, false), set_config('app.unscoped', @unscoped, false)";

    /// <summary>Scopes the connection to one tenant. <c>null</c> or <see cref="Guid.Empty"/> means no tenant, which sees nothing.</summary>
    public static async Task ScopeAsync(DbConnection connection, Guid? tenantId, CancellationToken ct)
    {
        await using var cmd = Build(connection, tenantId is { } t && t != Guid.Empty ? t.ToString() : string.Empty, "off");
        await cmd.ExecuteNonQueryAsync(ct);
        ScopedConnections.Add(1);
    }

    public static void Scope(DbConnection connection, Guid? tenantId)
    {
        using var cmd = Build(connection, tenantId is { } t && t != Guid.Empty ? t.ToString() : string.Empty, "off");
        cmd.ExecuteNonQuery();
        ScopedConnections.Add(1);
    }

    /// <summary>The explicit cross-tenant mode. <paramref name="reason"/> tags the audit counter (who asked for it).</summary>
    public static async Task UnscopeAsync(DbConnection connection, string reason, CancellationToken ct)
    {
        await using var cmd = Build(connection, string.Empty, "on");
        await cmd.ExecuteNonQueryAsync(ct);
        UnscopedConnections.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    public static void Unscope(DbConnection connection, string reason)
    {
        using var cmd = Build(connection, string.Empty, "on");
        cmd.ExecuteNonQuery();
        UnscopedConnections.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>
    /// Opens a raw connection in the explicit unscoped mode, for the whole-database consumers that talk to Npgsql directly
    /// (snapshot, restore, secret re-encryption, retention). Harmless when RLS is off: nothing reads the setting.
    /// </summary>
    public static async Task<NpgsqlConnection> OpenUnscopedAsync(string connectionString, string reason, CancellationToken ct)
    {
        var conn = new NpgsqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            await UnscopeAsync(conn, reason, ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static DbCommand Build(DbConnection connection, string tenant, string unscoped)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = Sql;
        AddParameter(cmd, "tenant", tenant);
        AddParameter(cmd, "unscoped", unscoped);
        return cmd;
    }

    private static void AddParameter(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
