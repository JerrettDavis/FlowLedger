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
        options.AddInterceptors(new ShardRouteGuard(shard, resolver));
        return shards.DataSource(shard);
    }
}

/// <summary>
/// Last line of defence against a context pinned to the wrong shard (for example a job scope whose tenant changed after the context was
/// built): on every connection open it re-resolves the context's tenant and refuses when the shard differs from the one the context was
/// routed to. The resolver is cached, so this costs a dictionary lookup.
/// </summary>
internal sealed class ShardRouteGuard(string shard, ITenantShardResolver resolver) : DbConnectionInterceptor
{
    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Check(eventData);
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Check(eventData);
        return ValueTask.FromResult(result);
    }

    private void Check(ConnectionEventData eventData)
    {
        if (eventData.Context is FlowLedgerDbContext { CurrentTenantId: { } tenant } && resolver.Resolve(tenant) != shard)
        {
            throw new InvalidOperationException(
                $"This context was routed to shard '{shard}' but its tenant now resolves to '{resolver.Resolve(tenant)}'. Refusing to open a connection to the wrong shard.");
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
        DependencyInjection.ConfigureLedgerContext(builder, root, shards.DataSource(shard), rowLevelSecurity, columnEncryption);
        return builder.Options;
    }

    private sealed class FixedTenantContext(Guid tenantId) : ITenantContext
    {
        public Guid TenantId { get; } = tenantId;

        public Guid UserId => TenantId;
    }
}
