using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>
/// Regression: the post-sync steps load rows untracked and write them back through the same DbContext the sync just used.
/// When that context still tracked the rows, attaching the untracked copies threw an identity conflict and the alias, rule and
/// enrichment steps all failed after every sync.
/// </summary>
[Collection("Integration")]
public sealed class CategorizationStoreSaveChangedTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public CategorizationStoreSaveChangedTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [DockerFact]
    public async Task SaveChanged_succeeds_when_the_context_already_tracks_the_same_rows()
    {
        var tenant = TestTenantContext.New();
        var account = await _fixture.SeedAccountAsync(tenant);
        await using var db = _fixture.CreateDbContext(tenant);

        var tx = Transaction.CreatePlanned(
            TenantId.From(tenant.TenantId), account, new Money(12m, Currency.Usd), TransactionDirection.Debit, "Coffee",
            new DateOnly(2026, 11, 1), FlowLedger.TestSupport.TestClock.Provider);
        db.Transactions.Add(tx);
        await db.SaveChangesAsync(); // the context now tracks tx, as it does straight after a sync

        var store = new CategorizationStore(db);
        var untrackedCopy = await store.LoadByIdsAsync([tx.Id]);

        var act = async () => await store.SaveChangedAsync(untrackedCopy);

        await act.Should().NotThrowAsync();
    }
}
