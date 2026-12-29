using System.Net;
using System.Text;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.SimpleFin;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure.Tests.Sync;

/// <summary>
/// The user's real scenario: the bridge answers 200 with working accounts AND an error for an institution that needs re-authentication
/// (the Arvest / Credit Karma case). The sync must succeed, yet leave a user-action connection issue behind, because that stored
/// issue is what Home Assistant turns into a <c>connection_attention</c> notification.
/// </summary>
[Collection("Integration")]
public sealed class SimpleFinPartialErrorHealthTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;

    public SimpleFinPartialErrorHealthTests(IntegrationTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class Bridge(string body) : HttpMessageHandler
    {
        public string Body { get; set; } = body;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
    }

    private const string Partial = """
        { "errors": ["Arvest needs attention", "Credit Karma needs attention"], "accounts": [
          { "org": { "id": "other", "name": "Other Bank" }, "id": "a1", "name": "Savings", "currency": "USD", "balance": "10", "transactions": [] } ] }
        """;

    private const string Clean = """
        { "errors": [], "accounts": [
          { "org": { "id": "other", "name": "Other Bank" }, "id": "a1", "name": "Savings", "currency": "USD", "balance": "10", "transactions": [] } ] }
        """;

    [DockerFact]
    public async Task A_sync_that_succeeds_with_bridge_errors_records_a_user_action_issue_and_recovery_clears_it()
    {
        var tenant = TestTenantContext.New();
        await using var db = _fixture.CreateDbContext(tenant);
        var store = new EfProviderConnectionStore(db, tenant);
        await store.SaveAsync("SimpleFIN", SimpleFinFinancialDataProvider.MemberId, "SimpleFIN Bridge", "Active");

        var bridge = new Bridge(Partial);
        SimpleFinFinancialDataProvider NewProvider() => new(
            new HttpClient(bridge) { BaseAddress = new Uri("https://bridge.example/simplefin/") },
            Options.Create(new SimpleFinOptions { AccessUrl = "https://u:p@bridge.example/simplefin" }),
            NullLogger<SimpleFinFinancialDataProvider>.Instance, TestClock.Provider);
        FinancialSyncService NewSync() => new(
            NewProvider(), db, tenant, new EfSyncCursorStore(db, tenant), NullLogger<FinancialSyncService>.Instance, health: store);

        await NewSync().SyncAsync(); // must not throw: the healthy accounts still sync

        var issue = (await store.ListAsync()).Single().Issue;
        issue.Should().NotBeNull("the bridge said institutions need attention");
        issue!.RequiresUserAction.Should().BeTrue();
        issue.Informational.Should().BeTrue("reads succeeded, so it must not gate unattended syncs");
        issue.Message.Should().Contain("Arvest needs attention").And.Contain("Credit Karma needs attention");

        bridge.Body = Clean; // the user re-authenticated at the bridge
        await NewSync().SyncAsync();

        (await store.ListAsync()).Single().Issue.Should().BeNull();
    }
}
