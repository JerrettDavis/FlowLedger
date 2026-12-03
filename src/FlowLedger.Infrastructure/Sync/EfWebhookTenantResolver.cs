using FlowLedger.Application.Abstractions;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Sync;

/// <summary>
/// Finds the tenant that owns a provider member id. The lookup has no tenant to route by, so it asks every ledger shard
/// (ADR 0023 P5; with sharding off there is one). It is explicitly unscoped on each.
/// </summary>
internal sealed class EfWebhookTenantResolver(Func<IReadOnlyList<FlowLedgerDbContext>> contexts) : IWebhookTenantResolver
{
    /// <summary>One database: the options the scoped context would use (sharding off).</summary>
    public EfWebhookTenantResolver(DbContextOptions<FlowLedgerDbContext> options)
        : this(() => [new FlowLedgerDbContext(options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance)])
    {
    }

    public async Task<Guid?> ResolveAsync(ConnectorId connector, string memberProviderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connector.Value) || string.IsNullOrWhiteSpace(memberProviderId))
        {
            return null;
        }

        // Explicitly unscoped: the whole point is to find the tenant from the member id.
        var owners = new List<Guid>();
        foreach (var db in contexts())
        {
            await using (db)
            {
                owners.AddRange(await db.ProviderConnections.AsNoTracking()
                    .Where(c => c.ProviderName == connector.Value && c.MemberProviderId == memberProviderId)
                    .Select(c => c.TenantId)
                    .Distinct()
                    .Take(2)
                    .ToListAsync(ct));
            }
        }

        // Provider ids are unique per connection; if two tenants claim one, refuse rather than guess.
        var distinct = owners.Distinct().Take(2).ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }
}
