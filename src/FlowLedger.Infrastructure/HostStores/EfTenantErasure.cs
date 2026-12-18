using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.HostStores;

/// <summary>
/// Per-tenant erasure (#169, #189). Deletes the tenant's rows from every EF-mapped tenant table (children first, from
/// <see cref="TenantDataCatalog"/>), then from any other table that carries a <c>tenant_id</c> column (the ad-hoc tables such as
/// <c>app_users</c> and <c>app_user_link_codes</c>, discovered from the database catalog so a table nobody listed is still cleared),
/// all in one transaction; then clears stored files and marks the registry row deleted. Hard delete: there is no retention window
/// (owner decision #169 may add one). The household tenant is refused. Idempotent.
/// </summary>
internal sealed class EfTenantErasure(
    FlowLedgerDbContext db,
    Guid protectedTenantId,
    IEnumerable<ITenantFileEraser> fileErasers,
    FlowLedger.Infrastructure.Sharding.ShardedContexts? sharded = null,
    IRetiredLedgerIds? retiredIds = null) : ITenantErasure
{
    // Tables that carry a tenant_id column but are not tenant data to delete here.
    private static readonly HashSet<string> NeverTouch = new(StringComparer.Ordinal) { "__EFMigrationsHistory", "tenants" };

    public string? RefusalFor(Guid tenantId) =>
        tenantId == Guid.Empty ? "A tenant id is required."
        : tenantId == protectedTenantId ? "The household tenant cannot be erased."
        : null;

    public async Task<TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (RefusalFor(tenantId) is { } refusal)
        {
            throw new TenantErasureRefusedException(refusal);
        }

        if (sharded is null)
        {
            return await EraseOnAsync(db, db, tenantId, alsoPrimary: false, ct);
        }

        // ADR 0023 P5: the tenant being erased is not the caller's tenant, so its rows are erased on ITS shard. The host-wide tables that
        // carry a tenant_id (app_users, link codes, audit events) and the registry row live on primary, so primary is erased and marked too.
        var shard = await sharded.Resolver.ResolveAsync(tenantId, ct);
        await using var onShard = await sharded.ForTenantAsync(tenantId, ct);
        await using var onPrimary = sharded.On(FlowLedger.Infrastructure.Sharding.LedgerShards.Primary, UnscopedTenantContext.Instance);
        return await EraseOnAsync(onShard, onPrimary, tenantId, shard != FlowLedger.Infrastructure.Sharding.LedgerShards.Primary, ct);
    }

    private async Task<TenantErasureResult> EraseOnAsync(FlowLedgerDbContext ledger, FlowLedgerDbContext host, Guid tenantId, bool alsoPrimary, CancellationToken ct)
    {
        var counts = await EraseRowsAsync(ledger, tenantId, ct);
        if (alsoPrimary)
        {
            foreach (var (table, n) in await EraseRowsAsync(host, tenantId, ct))
            {
                counts[table] = counts.GetValueOrDefault(table) + n;
            }
        }

        var files = 0;
        // #347: a re-keyed tenant's raw archive objects keep the pre-re-key id folder, so the retired id is erased too.
        var fileIds = new List<Guid> { tenantId };
        if (retiredIds is not null)
        {
            fileIds.AddRange((await retiredIds.ForAsync(tenantId, ct)).Where(id => id != Guid.Empty && id != protectedTenantId && id != tenantId));
        }

        foreach (var eraser in fileErasers)
        {
            foreach (var id in fileIds)
            {
                files += await eraser.EraseTenantAsync(id, ct);
            }
        }

        await MarkDeletedAsync(host, tenantId, ct);
        return new TenantErasureResult(tenantId, counts, files, DateTimeOffset.UtcNow);
    }

    private static async Task<Dictionary<string, int>> EraseRowsAsync(FlowLedgerDbContext db, Guid tenantId, CancellationToken ct)
    {
        var catalog = TenantDataCatalog.FromModel(db.Model);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            counts.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // ADR 0023 P3: erasure acts on the tenant being erased, which is not the caller's tenant. Under row-level security the
            // deletes only see rows of the tenant named by app.tenant_id, so scope this transaction (is_local = true, reverts at
            // commit) to exactly that tenant. A no-op for the policies when RLS is off.
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('app.tenant_id', {tenantId.ToString()}, true)", ct);

            // Tables other than the EF-mapped ones that carry a tenant_id column (ad-hoc tables), straight from the database catalog.
            var withTenantColumn = await db.Database.SqlQueryRaw<string>(
                "SELECT table_name AS \"Value\" FROM information_schema.columns " +
                "WHERE table_schema = 'public' AND column_name = 'tenant_id' ORDER BY table_name").ToListAsync(ct);
            var columns = catalog.ToDictionary(c => c.Table, c => c.TenantColumn, StringComparer.Ordinal);
            foreach (var table in withTenantColumn.Where(n => !columns.ContainsKey(n) && !NeverTouch.Contains(n)))
            {
                columns[TenantDataCatalog.Validate(table)] = "tenant_id";
            }

            // Delete children before the tables they reference, using the database's real foreign keys.
            var edges = (await db.Database.SqlQueryRaw<ForeignKeyEdge>(
                "SELECT cc.relname AS \"Child\", pc.relname AS \"Parent\" FROM pg_constraint c " +
                "JOIN pg_class cc ON cc.oid = c.conrelid JOIN pg_class pc ON pc.oid = c.confrelid " +
                "JOIN pg_namespace n ON n.oid = cc.relnamespace WHERE c.contype = 'f' AND n.nspname = 'public'").ToListAsync(ct))
                .Select(e => (e.Child, e.Parent)).ToList();

            foreach (var table in TenantDataCatalog.OrderChildrenFirst(columns.Keys, edges))
            {
                counts[table] = await DeleteAsync(
                    db, TenantDataCatalog.Quote("public") + "." + TenantDataCatalog.Quote(table), columns[table], tenantId, ct);
            }

            await tx.CommitAsync(ct);
        });

        return counts;
    }

    // The table and column are quoted identifiers that TenantDataCatalog validated against ^[a-z_][a-z0-9_]*$ (they come from the EF
    // model or the database catalog, never from a request); the tenant id is a parameter.
#pragma warning disable EF1002
    internal sealed record ForeignKeyEdge(string Child, string Parent);

    private static async Task<int> DeleteAsync(FlowLedgerDbContext db, string qualifiedTable, string tenantColumn, Guid tenantId, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            $"DELETE FROM {qualifiedTable} WHERE {TenantDataCatalog.Quote(tenantColumn)} = @t",
            [new NpgsqlParameter("t", tenantId)], ct);
#pragma warning restore EF1002

    private static async Task MarkDeletedAsync(FlowLedgerDbContext db, Guid tenantId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO tenants (id, status, deleted_at) VALUES (@t, 'deleted', now()) " +
            "ON CONFLICT (id) DO UPDATE SET status = 'deleted', deleted_at = COALESCE(tenants.deleted_at, now())",
            [new NpgsqlParameter("t", tenantId)], ct);
    }
}

/// <summary>Ledger ids a tenant used before it was re-keyed (#315), for stores whose objects keep the old id (raw archive folders, #347).</summary>
internal interface IRetiredLedgerIds
{
    Task<IReadOnlyList<Guid>> ForAsync(Guid currentLedgerTenantId, CancellationToken ct = default);
}
