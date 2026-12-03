using FlowLedger.Application.Features.Categories;
using FlowLedger.Application.Features.Insights;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// #271 (transfer slice): transfer detection pairs a leg with another leg of the same amount in a date window. The pairing must never
/// cross tenants: a tenant's lone 500.00 debit is not "half of a transfer" because some other tenant has a matching 500.00 credit.
/// </summary>
[Collection("Integration")]
[Trait("Invariant", "INV-01")]
public sealed class TransferTenantIsolationTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static Transaction Leg(TenantId tenant, AccountId account, decimal amount, TransactionDirection dir, DateOnly date)
        => Transaction.RecordActual(tenant, account, new Money(amount, Currency.Usd), dir, "Move money", date, date, TransactionSource.MxAggregation, TestClock.Provider);

    private static readonly DateOnly Day = new(2026, 11, 3);

    private async Task<(TestTenantContext A, TestTenantContext B, Guid[] ALegs, Guid BLeg)> SeedAsync()
    {
        var a = TestTenantContext.New();
        var b = TestTenantContext.New();
        var aChecking = await fixture.SeedAccountAsync(a, "A checking");
        var aSavings = await fixture.SeedAccountAsync(a, "A savings");
        var bChecking = await fixture.SeedAccountAsync(b, "B checking");

        await using var db = fixture.CreateDbContext(null);
        var out1 = Leg(TenantId.From(a.TenantId), aChecking, 500m, TransactionDirection.Debit, Day);
        var in1 = Leg(TenantId.From(a.TenantId), aSavings, 500m, TransactionDirection.Credit, Day);
        var lone = Leg(TenantId.From(b.TenantId), bChecking, 500m, TransactionDirection.Credit, Day);
        db.Transactions.AddRange(out1, in1, lone);
        await db.SaveChangesAsync();
        return (a, b, [out1.Id, in1.Id], lone.Id);
    }

    [DockerFact]
    public async Task Transfer_candidates_never_pair_a_leg_with_another_tenants_transaction()
    {
        var (a, b, aLegs, bLeg) = await SeedAsync();

        await using (var asB = fixture.CreateProductionStyleContext(b))
        {
            var candidates = await new EfTransactionAggregateStore(asB).ListTransferCandidatesAsync(100);
            candidates.Should().BeEmpty("B's only transaction has no partner inside B; A's matching legs are invisible to it");
        }

        await using var asA = fixture.CreateProductionStyleContext(a);
        (await new EfTransactionAggregateStore(asA).ListTransferCandidatesAsync(100)).Select(t => t.Id).Should().BeEquivalentTo(aLegs);
        _ = bLeg;
    }

    [DockerFact]
    public async Task Breakdown_reads_never_see_another_tenants_legs_even_when_named_by_id()
    {
        var (a, b, aLegs, _) = await SeedAsync();
        List<Guid> aAccounts;
        await using (var admin = fixture.CreateProductionStyleContext(null))
        {
            aAccounts = await admin.Transactions.Where(t => aLegs.Contains(t.Id)).Select(t => t.AccountId.Value).ToListAsync();
        }

        // Every restrictive flag off, a window around the legs, and tenant A's leg and account ids named outright.
        foreach (var credit in new[] { false, true })
        {
            var filter = new BreakdownRowFilter(Day.AddDays(-30), Day.AddDays(30), credit, aAccounts, [], aLegs, []);

            await using (var asA = fixture.CreateProductionStyleContext(a))
            {
                // Positive control: the same calls as the owner do see the legs, so a zero for B means something.
                (await new EfBreakdownStore(asA).CountTransferLegsAsync(filter)).Should().BeGreaterThan(0, "A sees its own transfer legs (credit={0})", credit);
            }

            await using var asB = fixture.CreateProductionStyleContext(b);
            var store = new EfBreakdownStore(asB);
            (await store.CountTransferLegsAsync(filter)).Should().Be(0);
            (await store.SumAsync(filter with { TransferIds = [] })).Should().Be(0m);
            (await store.TopAsync(filter with { TransferIds = [] }, 50)).Select(t => t.Id).Should().NotIntersectWith(aLegs);
            (await store.ListSplitAsync(filter with { TransferIds = [] })).Select(t => t.Id).Should().NotIntersectWith(aLegs);
            (await store.DailyAsync(filter with { TransferIds = [] })).Should().BeEmpty();
            var totals = await store.TotalsAsync(filter with { TransferIds = [] }, Day);
            (totals.Current, totals.CurrentRows, totals.Previous).Should().Be((0m, 0L, 0m));
            foreach (var by in Enum.GetValues<BreakdownGroupBy>())
            {
                (await store.GroupAsync(filter with { TransferIds = [] }, by)).Should().BeEmpty("B has no row in A's accounts");
            }
        }
    }

    [DockerFact]
    public async Task A_categorization_run_by_one_tenant_never_links_or_categorizes_another_tenants_legs()
    {
        var (a, b, aLegs, bLeg) = await SeedAsync();

        await using (var asB = fixture.CreateProductionStyleContext(b))
        {
            var service = new CategorizationService(new CategorizationStore(asB), new CategoryRepository(asB), new AccountRepository(asB), b, new CategorizationOptions(), new FlowLedger.Application.Features.LocalAi.LocalAiOptions());
            var result = await service.RunAsync();
            result.TransfersLinked.Should().Be(0, "B has a single leg and no partner of its own");
            result.Transfers.Should().Be(0);
        }

        await using var admin = fixture.CreateProductionStyleContext(null);
        var rows = await admin.Transactions.AsNoTracking().ToListAsync();
        rows.Single(t => t.Id == bLeg).TransferLinkId.Should().BeNull("a lone leg must not be linked to another tenant's transaction");
        rows.Where(t => aLegs.Contains(t.Id)).Should().OnlyContain(t => t.TransferLinkId == null, "tenant A's legs were not part of B's run");
    }

    [DockerFact]
    public async Task A_scoped_run_for_one_leg_does_not_reach_across_tenants_for_its_partner()
    {
        var (_, b, _, bLeg) = await SeedAsync();

        await using (var asB = fixture.CreateProductionStyleContext(b))
        {
            var service = new CategorizationService(new CategorizationStore(asB), new CategoryRepository(asB), new AccountRepository(asB), b, new CategorizationOptions(), new FlowLedger.Application.Features.LocalAi.LocalAiOptions());
            var result = await service.RunForAsync([bLeg]);
            result.TransfersLinked.Should().Be(0);
        }

        await using var admin = fixture.CreateProductionStyleContext(null);
        (await admin.Transactions.AsNoTracking().SingleAsync(t => t.Id == bLeg)).TransferLinkId.Should().BeNull();
    }
}
