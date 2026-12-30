using System.Collections.Concurrent;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>One ledger shard: its name and its (real, password included) connection string.</summary>
internal sealed record ShardConnection(string Name, string ConnectionString);

/// <summary>A tenant is assigned to a shard this process has no connection string for. Never silently routed elsewhere.</summary>
internal sealed class UnknownShardException(string shard)
    : InvalidOperationException($"Shard '{shard}' has no connection string. Set ConnectionStrings:{ShardingSettings.ConnectionPrefix}{shard}.");

/// <summary>
/// The single place that knows which ledger databases exist and how to reach them (ADR 0023 P5). With sharding off it is exactly one
/// shard, <c>primary</c>, backed by the process's shared <see cref="NpgsqlDataSource"/> (so nothing about the single-database path changes).
/// With sharding on it adds one bounded, named data source per <c>ConnectionStrings:flowledger-shard-&lt;name&gt;</c>. Every code path that opens
/// a ledger connection goes through here (an architecture test enforces it), so a connection to the wrong database cannot be opened by
/// accident.
/// </summary>
internal sealed class LedgerShards : IDisposable
{
    /// <summary>Open a second tenant scope, resolving its own shard when sharding is enabled.</summary>
    internal async Task<FlowLedgerDbContext> ForTenantAsync(IServiceProvider services, ITenantContext tenant, CancellationToken ct)
    {
        if (Enabled)
        {
            return await services.GetRequiredService<ShardedContexts>().ForTenantAsync(tenant.TenantId, ct);
        }

        var options = services.GetRequiredService<DbContextOptions<FlowLedgerDbContext>>();
        return new FlowLedgerDbContext(options, new NoOpDomainEventDispatcher(), tenant);
    }

    public const string Primary = ShardingSettings.PrimaryName;

    private readonly Dictionary<string, string> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<NpgsqlDataSource>> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostDb> _hosts = new(StringComparer.Ordinal);
    private readonly DatabaseConnectionOptions _options;

    public LedgerShards(IConfiguration configuration, NpgsqlDataSource? primarySource = null)
    {
        var settings = ShardingSettings.From(configuration);
        settings.Validate();
        Enabled = settings.Enabled;
        _options = DatabaseConnectionOptions.From(configuration);

        var primary = settings.PrimaryConnection
            ?? throw new InvalidOperationException("Required connection string 'flowledger' was not found.");
        _connections[Primary] = primary;
        if (primarySource is not null)
        {
            _sources[Primary] = new Lazy<NpgsqlDataSource>(primarySource);
        }

        if (Enabled)
        {
            foreach (var (name, connection) in settings.Extra)
            {
                _connections[name] = connection;
            }
        }

        Names = [.. _connections.Keys.OrderBy(n => n == Primary ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal)];
    }

    /// <summary><c>TenantProtection:Sharding</c>. False means a single database and no directory lookups.</summary>
    public bool Enabled { get; }

    /// <summary>Shard names, <c>primary</c> first.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Every shard with its connection string, <c>primary</c> first.</summary>
    public IEnumerable<ShardConnection> All => Names.Select(n => new ShardConnection(n, _connections[n]));

    /// <summary>The primary shard's connection string: where every host-wide table (registry, users, audit, job history, settings) lives.</summary>
    public string PrimaryConnectionString => _connections[Primary];

    public bool Contains(string shard) => _connections.ContainsKey(shard);

    public string ConnectionString(string shard) =>
        _connections.TryGetValue(shard, out var cs) ? cs : throw new UnknownShardException(shard);

    /// <summary>The shard's shared, bounded pool (created on first use).</summary>
    public NpgsqlDataSource DataSource(string shard)
    {
        var connection = ConnectionString(shard);
        return _sources.GetOrAdd(shard, _ => new Lazy<NpgsqlDataSource>(() => DatabaseDataSource.Create(connection, _options))).Value;
    }

    /// <summary>An unscoped context factory over one shard, for host-level work and migrations (no tenant filter, no interceptors).</summary>
    public HostDb HostFor(string shard) => _hosts.GetOrAdd(shard, s => new HostDb(DataSource(s)));

    public void Dispose()
    {
        foreach (var (name, source) in _sources)
        {
            if (name != Primary && source.IsValueCreated)
            {
                source.Value.Dispose();
            }
        }
    }
}
