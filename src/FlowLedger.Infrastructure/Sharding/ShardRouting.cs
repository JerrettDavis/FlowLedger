using System.Data.Common;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>
/// Routing for the scoped <see cref="FlowLedgerDbContext"/> (ADR 0023 P5): picks the shard of the context's tenant when the context is
/// built. A context built for the explicit unscoped scope goes to <c>primary</c> (the host-wide tables); cross-tenant work must iterate
/// the shards instead (see <see cref="ShardedContexts"/>).
/// </summary>
internal static class ShardRouting
{
    /// <summary>The data source for the context being configured, plus a guard that refuses to open it for any other shard.</summary>
    public static NpgsqlDataSource Route(DbContextOptionsBuilder options, IServiceProvider services)
    {
        var shards = services.GetRequiredService<LedgerShards>();
        var tenant = services.GetService<ITenantContext>()
            ?? throw new InvalidOperationException("Sharding is on but no ITenantContext is registered: a ledger context cannot be routed without a tenant.");
        if (tenant is UnscopedTenantContext)
        {
            return shards.DataSource(LedgerShards.Primary);
        }

        var resolver = services.GetRequiredService<ITenantShardResolver>();
        var shard = resolver.Resolve(tenant.TenantId); // throws TenantResolutionException / UnknownShardException: fail closed
        return shards.DataSource(shard);
    }
}

/// <summary>
/// Last line of defence against a context pinned to the wrong shard (for example a job scope whose tenant changed after the context was
/// built): on every connection open it re-resolves the context's tenant and refuses when the connection points at another shard's database.
/// The resolver is cached, so this costs a dictionary lookup.
/// </summary>
internal sealed class ShardRouteGuard(ITenantShardResolver resolver, LedgerShards shards) : DbConnectionInterceptor
{
    // One shared instance for every context (EF builds a new internal service provider per distinct interceptor instance, so a per-context
    // guard would rebuild EF's services on every request). The shard a connection points at is read from the connection itself.
    private readonly Dictionary<string, (string Host, int Port, string Database)> _targets = shards.All.ToDictionary(
        s => s.Name,
        s => { var b = new NpgsqlConnectionStringBuilder(s.ConnectionString); return (b.Host ?? string.Empty, b.Port, b.Database ?? string.Empty); },
        StringComparer.Ordinal);

    // After the open: a connection built from a data source only knows its host and port once it is open. Nothing has been sent on it yet.
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        Check(connection, eventData);
        base.ConnectionOpened(connection, eventData);
    }

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Check(connection, eventData);
        return base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private void Check(DbConnection connection, ConnectionEventData eventData)
    {
        if (eventData.Context is not FlowLedgerDbContext { CurrentTenantId: { } tenant } || connection is not NpgsqlConnection npgsql)
        {
            return; // unscoped contexts are host-level (primary) or explicitly placed: nothing to compare
        }

        var expected = resolver.Resolve(tenant);
        if (!_targets.TryGetValue(expected, out var target)
            || !string.Equals(npgsql.Host, target.Host, StringComparison.OrdinalIgnoreCase)
            || npgsql.Port != target.Port
            || !string.Equals(npgsql.Database, target.Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"This context was routed to a different database than its tenant's shard '{expected}' (the tenant moved, or the context was built for another tenant; connection {npgsql.Host}:{npgsql.Port}/{npgsql.Database}, expected {target.Host}:{target.Port}/{target.Database}). Refusing to open a connection to the wrong shard.");
        }
    }
}

/// <summary>
/// Creates ledger contexts on an explicitly chosen shard, for code that is not running as the request's tenant: the cross-shard webhook
/// lookup, tenant erasure of another tenant, tenant moves. Contexts carry the same row-level-security and column-encryption interceptors
/// as the request contexts.
/// </summary>
internal sealed class ShardedContexts(IServiceProvider root, LedgerShards shards, ITenantShardResolver resolver, bool rowLevelSecurity, bool columnEncryption)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DbContextOptions<FlowLedgerDbContext>> _options = new(StringComparer.Ordinal);

    public LedgerShards Shards => shards;

    public ITenantShardResolver Resolver => resolver;

    /// <summary>A context scoped to <paramref name="tenantId"/>, on that tenant's shard.</summary>
    public FlowLedgerDbContext ForTenant(Guid tenantId) => On(resolver.Resolve(tenantId), new FixedTenantContext(tenantId));

    public async Task<FlowLedgerDbContext> ForTenantAsync(Guid tenantId, CancellationToken ct) =>
        On(await resolver.ResolveAsync(tenantId, ct), new FixedTenantContext(tenantId));

    /// <summary>An unscoped (all tenants of that shard) context on one named shard.</summary>
    public FlowLedgerDbContext Unscoped(string shard) => On(shard, UnscopedTenantContext.Instance);

    public FlowLedgerDbContext On(string shard, ITenantContext tenant) =>
        new(_options.GetOrAdd(shard, Build), new NoOpDomainEventDispatcher(), tenant);

    private DbContextOptions<FlowLedgerDbContext> Build(string shard)
    {
        var builder = new DbContextOptionsBuilder<FlowLedgerDbContext>();
        DependencyInjection.ConfigureLedgerContext(builder, root, shards.DataSource(shard), rowLevelSecurity, columnEncryption, sharding: true);
        return builder.Options;
    }

    private sealed class FixedTenantContext(Guid tenantId) : ITenantContext
    {
        public Guid TenantId { get; } = tenantId;

        public Guid UserId => TenantId;
    }
}
