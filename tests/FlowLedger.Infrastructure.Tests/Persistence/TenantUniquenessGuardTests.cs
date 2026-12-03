using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// #271: a unique constraint on a tenant-owned table that does not include the tenant column is a cross-tenant side channel (tenant B
/// cannot create a row because tenant A already holds that key, which also tells B the key exists) and, for an upsert by natural key, a
/// cross-tenant write path. Model-driven: a new tenant-owned unique index is checked without anyone remembering to list it.
/// </summary>
public sealed class TenantUniquenessGuardTests
{
    /// <summary>Unique indexes that are deliberately global within a tenant-owned table. None today; add one with a reason.</summary>
    private static readonly Dictionary<string, string> Allowed = new()
    {
        ["SheetPaymentRecord:index ux_sheet_payments_bill_month"] = "scoped by BillId, the globally unique surrogate id of a bill owned by exactly one tenant, so two tenants can never collide",
    };

    private static FlowLedgerDbContext Context() =>
        new(new DbContextOptionsBuilder<FlowLedgerDbContext>().UseNpgsql("Host=localhost;Database=never_connected;Username=x;Password=x").Options,
            new NoOpDomainEventDispatcher(),
            TestTenantContext.New());

    [Fact]
    public void Every_unique_index_and_key_on_a_tenant_owned_table_includes_the_tenant_or_is_listed()
    {
        using var ctx = Context();
        var offenders = new List<string>();
        var checkedCount = 0;
        foreach (var entity in ctx.Model.GetEntityTypes().Where(e => !e.IsOwned() && e.FindProperty("TenantId") is not null))
        {
            var constraints = entity.GetIndexes().Where(i => i.IsUnique).Select(i => (Name: $"index {i.GetDatabaseName()}", Props: i.Properties))
                .Concat(entity.GetKeys().Select(k => (Name: $"key {k.GetName()}", k.Properties)));
            foreach (var (name, props) in constraints)
            {
                checkedCount++;
                var hasTenant = props.Any(p => p.Name == "TenantId");
                // A key made of one surrogate guid is globally unique by construction and says nothing about other tenants.
                var surrogate = props.Count == 1 && props[0].ClrType == typeof(Guid) && props[0].IsPrimaryKey();
                if (!hasTenant && !surrogate && !Allowed.ContainsKey($"{entity.ClrType.Name}:{name}"))
                {
                    offenders.Add($"{entity.ClrType.Name}: {name} on ({string.Join(", ", props.Select(p => p.Name))})");
                }
            }
        }

        checkedCount.Should().BeGreaterThan(20, "the guard must find the unique constraints or it proves nothing");
        offenders.Should().BeEmpty("a unique constraint on tenant data must be scoped by tenant, or two tenants collide on it");
    }
}
