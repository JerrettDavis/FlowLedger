using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Infrastructure.Tests.Sync;

/// <summary>Pending -> posted transitions must settle the existing row, never duplicate it.</summary>
[Collection("Integration")]
public sealed class PendingSettlementTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    public PendingSettlementTests(IntegrationTestFixture fixture) => _fixture = fixture;
    public async Task InitializeAsync() => await _fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly DateOnly Today = new(2026, 11, 10);

    private static ProviderTransaction Tx(string id, bool pending, DateOnly date) =>
        new(id, "acct-1", date, pending, new Money(-42.50m, new Currency("USD")), "COFFEE SHOP", "Coffee", null);

    private Task<(int Added, int Rows)> RunAsync(TestTenantContext tenant, params ProviderTransaction[] txs) => RunWithAsync(null, tenant, txs);

    /// <summary>Runs one sync with an explicit fingerprint protector (null: the suite default), so a test can mix clear and blind stages.</summary>
    private async Task<(int Added, int Rows)> RunWithAsync(FlowLedger.Application.Abstractions.IFingerprintProtector? protector, TestTenantContext tenant, params ProviderTransaction[] txs)
    {
        await using var db = _fixture.CreateDbContext(tenant);
        var svc = new FinancialSyncService(new ScriptedProvider(txs), db, tenant,
            new EfSyncCursorStore(db, tenant), NullLogger<FinancialSyncService>.Instance, clock: TestClock.Provider, fingerprints: protector);
        var r = await svc.SyncAsync();
        await using var v = _fixture.CreateDbContext(tenant);
        return (r.TransactionsAdded, await v.Transactions.CountAsync());
    }

    [DockerFact]
    public async Task Same_provider_id_pending_then_posted_settles_in_place()
    {
        var tenant = TestTenantContext.New();
        (await RunAsync(tenant, Tx("t1", true, Today))).Should().Be((1, 1));
        var second = await RunAsync(tenant, Tx("t1", false, Today.AddDays(1)));
        second.Should().Be((0, 1));

        await using var v = _fixture.CreateDbContext(tenant);
        var row = await v.Transactions.SingleAsync();
        row.Status.Should().Be(TransactionStatus.Posted);
        row.PostedDate.Should().Be(Today.AddDays(1));
    }

    [DockerFact]
    public async Task Posted_record_with_new_id_absorbs_matching_pending_row()
    {
        var tenant = TestTenantContext.New();
        await RunAsync(tenant, Tx("pending-1", true, Today));
        var second = await RunAsync(tenant, Tx("posted-1", false, Today.AddDays(2)));
        second.Should().Be((0, 1));

        // A third sync with the posted id must dedupe (fingerprint was adopted).
        (await RunAsync(tenant, Tx("posted-1", false, Today.AddDays(2)))).Should().Be((0, 1));
    }

    private static ProviderTransaction TxAmount(string id, bool pending, DateOnly date, decimal amount, string desc = "RIVERSIDE GRILL")
        => new(id, "acct-1", date, pending, new Money(-amount, new Currency("USD")), desc, desc, null);

    [DockerFact]
    public async Task Posted_tip_total_absorbs_the_pending_authorization_instead_of_double_counting()
    {
        // #104: $20.00 authorization (P1) posts as $24.00 under a new id (P2) and P1 is never returned again.
        var tenant = TestTenantContext.New();
        await RunAsync(tenant, TxAmount("P1", true, Today, 20.00m));

        var second = await RunAsync(tenant, TxAmount("P2", false, Today.AddDays(1), 24.00m));

        second.Rows.Should().Be(1, "exactly one row must remain for the meal");
        await using var v = _fixture.CreateDbContext(tenant);
        var row = await v.Transactions.SingleAsync();
        row.Status.Should().Be(TransactionStatus.Posted);
        row.Amount.Amount.Should().Be(24.00m);
    }

    [DockerFact]
    public async Task Pending_row_the_provider_stopped_returning_is_excluded_after_the_ttl()
    {
        var tenant = TestTenantContext.New();
        var old = TestClock.Today.AddDays(-20);
        await RunAsync(tenant, TxAmount("HOLD", true, old, 100m, "FUEL PREAUTH"));

        // The hold vanished: later syncs return something unrelated.
        await RunAsync(tenant, TxAmount("OTHER", false, TestClock.Today, 5m, "UNRELATED"));

        await using var v = _fixture.CreateDbContext(tenant);
        var hold = (await v.Transactions.ToListAsync()).Single(t => t.Description == "FUEL PREAUTH"); // filtered in memory: the description is encrypted when the suite switch is on
        hold.Status.Should().Be(TransactionStatus.Skipped, "stale pending holds must not count as spend");
    }

    [DockerFact]
    public async Task Recent_pending_row_is_left_alone()
    {
        var tenant = TestTenantContext.New();
        var recent = TestClock.Today.AddDays(-2);
        await RunAsync(tenant, TxAmount("HOLD2", true, recent, 100m, "HOTEL HOLD"));
        await RunAsync(tenant, TxAmount("OTHER2", false, TestClock.Today, 5m, "UNRELATED"));

        await using var v = _fixture.CreateDbContext(tenant);
        (await v.Transactions.ToListAsync()).Single(t => t.Description == "HOTEL HOLD").Status.Should().Be(TransactionStatus.Pending);
    }

    // ── rollout stages: rows stored in one form must be found, settled and kept alive by a sync running in the other ──

    private static FlowLedger.Application.Abstractions.IFingerprintProtector Clear => FlowLedger.Application.Abstractions.PassthroughFingerprintProtector.Instance;

    private static readonly BlindFingerprintRig Keys = new();

    private static FlowLedger.Application.Abstractions.IFingerprintProtector Blind(BlindFingerprintMode mode) => Keys.Protector(mode);

    [DockerFact]
    public async Task Pending_row_stored_clear_settles_in_place_when_the_posted_record_arrives_under_the_blind_fingerprint()
    {
        var tenant = TestTenantContext.New();
        var blind = Blind(BlindFingerprintMode.WriteBlind);
        (await RunWithAsync(Clear, tenant, Tx("t1", true, Today))).Should().Be((1, 1));

        (await RunWithAsync(blind, tenant, Tx("t1", false, Today.AddDays(1)))).Should().Be((0, 1), "the clear row and the blind lookup are the same transaction");

        await using var v = _fixture.CreateDbContext(tenant);
        (await v.Transactions.SingleAsync()).Status.Should().Be(TransactionStatus.Posted);
    }

    [DockerFact]
    public async Task Pending_row_stored_blind_settles_in_place_for_a_sync_that_still_writes_clear()
    {
        var tenant = TestTenantContext.New();
        (await RunWithAsync(Blind(BlindFingerprintMode.WriteBlind), tenant, Tx("t1", true, Today))).Should().Be((1, 1));

        (await RunWithAsync(Blind(BlindFingerprintMode.ReadBoth), tenant, Tx("t1", false, Today.AddDays(1)))).Should().Be((0, 1));
    }

    [DockerFact]
    public async Task Posted_record_with_a_new_id_absorbs_a_pending_row_stored_in_the_other_form_and_adopts_its_fingerprint()
    {
        var tenant = TestTenantContext.New();
        var blind = Blind(BlindFingerprintMode.WriteBlind);
        await RunWithAsync(Clear, tenant, Tx("pending-1", true, Today));

        (await RunWithAsync(blind, tenant, Tx("posted-1", false, Today.AddDays(2)))).Should().Be((0, 1));
        (await RunWithAsync(blind, tenant, Tx("posted-1", false, Today.AddDays(2)))).Should().Be((0, 1), "the adopted fingerprint is the blind one and dedupes");
        (await RunWithAsync(Blind(BlindFingerprintMode.ReadBoth), tenant, Tx("posted-1", false, Today.AddDays(2)))).Should().Be((0, 1), "even a sync still writing clear finds it through the dual lookup");

        await using var v = _fixture.CreateDbContext(tenant);
        (await v.Transactions.SingleAsync()).Fingerprint!.IsBlind.Should().BeTrue();
    }

    [DockerFact]
    public async Task A_pending_hold_stored_clear_that_the_provider_still_reports_is_not_retired_by_a_blind_sync()
    {
        var tenant = TestTenantContext.New();
        var old = TestClock.Today.AddDays(-20);
        await RunWithAsync(Clear, tenant, TxAmount("HOLD", true, old, 100m, "FUEL PREAUTH"));

        await RunWithAsync(Blind(BlindFingerprintMode.WriteBlind), tenant, TxAmount("HOLD", true, old, 100m, "FUEL PREAUTH"));

        await using var v = _fixture.CreateDbContext(tenant);
        (await v.Transactions.SingleAsync()).Status.Should().Be(TransactionStatus.Pending, "the report seen in the other form keeps the hold alive");
    }

    private sealed class ScriptedProvider(ProviderTransaction[] txs) : IFinancialDataProvider
    {
        public string ProviderName => "Simulated";
        public ProviderCapabilities Capabilities => ProviderCapabilities.Accounts;
        public ConnectorTraits Traits => ConnectorTraits.PerTenantAccess | ConnectorTraits.ProvisionsLocally | ConnectorTraits.SeedsDemoData;
        public Task<ProviderMemberRef> BeginConnectionAsync(TenantId t, CancellationToken ct = default)
            => Task.FromResult(new ProviderMemberRef("m1", "Bank", ConnectionStatus.Connected));
        public Task<ConnectionStatus> GetConnectionStatusAsync(string m, CancellationToken ct = default)
            => Task.FromResult(ConnectionStatus.Connected);
        public Task<IReadOnlyList<ProviderAccount>> GetAccountsAsync(string m, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ProviderAccount>>([
                new ProviderAccount("acct-1", "Checking", "CHECKING",
                    new Money(100m, new Currency("USD")), null, "USD")]);
        public Task<TransactionPage> GetTransactionsAsync(string a, SyncCursor c, int p = 100, CancellationToken ct = default)
            => Task.FromResult(new TransactionPage(txs, new SyncCursor("c"), false));
        public Task VerifyWebhookAsync(ReadOnlyMemory<byte> b, string s, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ProviderWebhookEvent> ParseWebhookAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
