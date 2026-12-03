using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>
/// ADR 0023 P5 settings. Off by default: <c>TenantProtection:Sharding=false</c> keeps one ledger database (<c>ConnectionStrings:flowledger</c>)
/// exactly as before and consults nothing. On: the tenant directory must be on (the <c>shards</c> table is the routing map), the
/// <c>primary</c> shard is <c>ConnectionStrings:flowledger</c>, and every further shard is <c>ConnectionStrings:flowledger-shard-&lt;name&gt;</c>
/// with its own database and its own credentials, so a leaked connection string exposes one shard.
/// </summary>
internal sealed record ShardingSettings(bool Enabled, bool DirectoryEnabled, string? PrimaryConnection, string? DirectoryConnection, IReadOnlyDictionary<string, string> Extra)
{
    public const string FlagKey = "TenantProtection:Sharding";
    public const string PrimaryName = "primary";
    public const string ConnectionPrefix = "flowledger-shard-";
    public const string MigratorPrefix = "flowledger-migrator-shard-";

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue(FlagKey, false);

    /// <summary>1 to 32 characters from a-z, 0-9, '_' and '-', starting with a letter (a shard name becomes a config key and a folder name).</summary>
    public static bool IsValidName(string name) =>
        name.Length is >= 1 and <= 32
        && name[0] is >= 'a' and <= 'z'
        && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    public static ShardingSettings From(IConfiguration configuration)
    {
        var extra = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in configuration.GetSection("ConnectionStrings").GetChildren())
        {
            if (child.Key.StartsWith(ConnectionPrefix, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(child.Value))
            {
                extra[child.Key[ConnectionPrefix.Length..].ToLowerInvariant()] = child.Value;
            }
        }

        return new ShardingSettings(
            IsEnabled(configuration),
            configuration.GetValue<bool>(TenantDirectorySettings.FlagKey),
            configuration.GetConnectionString("flowledger"),
            configuration.GetConnectionString(TenantDirectorySettings.ConnectionName),
            extra);
    }

    /// <summary>The startup guard. Throws when sharding is enabled but misconfigured; a no-op while disabled.</summary>
    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (!DirectoryEnabled)
        {
            throw new InvalidOperationException($"{FlagKey} is true but {TenantDirectorySettings.FlagKey} is not: the tenant directory holds the tenant-to-shard map.");
        }

        if (string.IsNullOrWhiteSpace(PrimaryConnection))
        {
            throw new InvalidOperationException("ConnectionStrings:flowledger (the primary shard) is not set.");
        }

        var all = new List<(string Name, string Connection)> { (PrimaryName, PrimaryConnection) };
        foreach (var (name, connection) in Extra)
        {
            if (!IsValidName(name) || string.Equals(name, PrimaryName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Shard name '{name}' is not allowed: use 1 to 32 characters from a-z, 0-9, '_' and '-', starting with a letter, and not '{PrimaryName}' (the primary shard is ConnectionStrings:flowledger).");
            }

            all.Add((name, connection));
        }

        for (var i = 0; i < all.Count; i++)
        {
            if (TenantDirectorySettings.SameStore(all[i].Connection, DirectoryConnection))
            {
                throw new InvalidOperationException($"Shard '{all[i].Name}' points at the tenant directory store. A ledger shard and the directory must be separate databases.");
            }

            for (var j = i + 1; j < all.Count; j++)
            {
                if (TenantDirectorySettings.SameStore(all[i].Connection, all[j].Connection)
                    || SameDatabase(all[i].Connection, all[j].Connection))
                {
                    throw new InvalidOperationException($"Shards '{all[i].Name}' and '{all[j].Name}' address the same database. Every shard needs a database of its own.");
                }

                if (string.Equals(UserOf(all[i].Connection), UserOf(all[j].Connection), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Shards '{all[i].Name}' and '{all[j].Name}' use the same database user. Give every shard distinct credentials so a leaked connection string exposes one shard.");
                }
            }
        }
    }

    private static string? UserOf(string connection) => new Npgsql.NpgsqlConnectionStringBuilder(connection).Username;

    private static bool SameDatabase(string a, string b)
    {
        var x = new Npgsql.NpgsqlConnectionStringBuilder(a);
        var y = new Npgsql.NpgsqlConnectionStringBuilder(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port && string.Equals(x.Database, y.Database, StringComparison.Ordinal);
    }
}
