using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.QuickBooks;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.Tests.Sync;

[Collection("Integration")]
public sealed class QuickBooksConnectionTests(IntegrationTestFixture fixture)
{
    private sealed class Intuit : HttpMessageHandler, IHttpClientFactory
    {
        public bool ShowPosted { get; set; }
        public bool IncludeAdditional { get; set; }
        public string? TransferRequest { get; private set; }
        public int Posts { get; private set; }
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "sandbox-quickbooks.api.intuit.com")
            {
                request.Headers.Authorization!.Parameter.Should().Be("private-access-2");
                var query = Uri.UnescapeDataString(request.RequestUri.Query);
                var json = """{"QueryResponse":{}}""";
                if (request.RequestUri.AbsolutePath.EndsWith("/preferences", StringComparison.Ordinal))
                {
                    json = """{"Preferences":{"CurrencyPrefs":{"HomeCurrency":{"value":"USD"}}}}""";
                }
                if (query.Contains("FROM Account ", StringComparison.Ordinal))
                {
                    json = """{"QueryResponse":{"Account":[{"Id":"10","FullyQualifiedName":"Bank","AccountType":"Bank"},{"Id":"11","FullyQualifiedName":"Supplies","AccountType":"Expense"},{"Id":"12","FullyQualifiedName":"Savings","AccountType":"Bank","CurrencyRef":{"value":"USD"}}]}}""";
                }
                if (query.Contains("FROM Deposit ", StringComparison.Ordinal))
                {
                    json = """{"QueryResponse":{"Deposit":[{"Id":"20","DepositToAccountRef":{"value":"10"},"TxnDate":"2026-01-02","TotalAmt":32,"Line":[{"Amount":12,"Description":"Part one"},{"Amount":20,"Description":"Part two"}]}]}}""";
                }
                if (ShowPosted && query.Contains("FROM Transfer ", StringComparison.Ordinal))
                {
                    json = """{"QueryResponse":{"Transfer":[{"Id":"72","FromAccountRef":{"value":"10"},"ToAccountRef":{"value":"12"},"TxnDate":"2026-01-02","Amount":9,"CurrencyRef":{"value":"USD"}}]}}""";
                }
                if (IncludeAdditional && query.Contains("FROM Purchase ", StringComparison.Ordinal))
                {
                    json = """{"QueryResponse":{"Purchase":[{"Id":"90","AccountRef":{"value":"10"},"TxnDate":"2026-01-02","TotalAmt":42,"CurrencyRef":{"value":"USD"}}]}}""";
                }
                if (IncludeAdditional && query.Contains("FROM Transfer ", StringComparison.Ordinal))
                {
                    json = """{"QueryResponse":{"Transfer":[{"Id":"95","FromAccountRef":{"value":"10"},"ToAccountRef":{"value":"12"},"TxnDate":"2026-01-02","Amount":66,"CurrencyRef":{"value":"USD"}}]}}""";
                }
                if (request.Method == HttpMethod.Post)
                {
                    if (request.RequestUri.AbsolutePath.EndsWith("/transfer", StringComparison.Ordinal))
                    {
                        var transfer = await request.Content!.ReadAsStringAsync(cancellationToken);
                        transfer.Should().Contain("""" "ToAccountRef":{"value":"12"}"""".Trim());
                        if (TransferRequest is null)
                        {
                            TransferRequest = request.RequestUri.Query;
                            throw new HttpRequestException("Response lost");
                        }
                        request.RequestUri.Query.Should().Be(TransferRequest);
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { Transfer = new { Id = "72" } }, options: System.Text.Json.JsonSerializerOptions.Default) };
                    }
                    Posts++;
                    request.RequestUri.AbsolutePath.Should().EndWith("/purchase");
                    (await request.Content!.ReadAsStringAsync(cancellationToken)).Should().Contain("Supplies");
                    (await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken)).GetProperty("Line").GetArrayLength().Should().Be(2);
                    json = """{"Purchase":{"Id":"21"}}""";
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            }
            request.Headers.Authorization!.Scheme.Should().Be("Basic");
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Calls++;
            if (Calls == 3)
            {
                request.RequestUri!.AbsolutePath.Should().EndWith("/revoke");
                body.Should().Contain("private-refresh-2");
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            body.Should().Contain(Calls == 1 ? "code=sample" : "refresh_token=private-refresh-1");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = $"private-access-{Calls}", refresh_token = $"private-refresh-{Calls}", expires_in = Calls == 1 ? 30 : 3600 })
            };
        }
    }

    [DockerFact]
    public async Task PersonalAppSetupRequiresEncryptedSelfHostingAndStaysPrivateToOneLogin()
    {
        await fixture.ResetAsync();
        var owner = TestTenantContext.New();
        var other = new TestTenantContext(owner.TenantId);
        await using var db = fixture.CreateDbContext(owner);
        await using var guestDb = fixture.CreateDbContext(other);
        using var intuit = new Intuit();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var setup = new QuickBooksSetup("personal-app", "sample-credential", "https://self.example/quickbooks/callback", false);
        QuickBooksConnection Create() => new(db, owner, config, intuit, TimeProvider.System);
        (await Create().StatusAsync(default)).NeedsEncryption.Should().BeTrue();
        var configure = () => Create().ConfigureAsync(setup, default);
        await configure.Should().ThrowAsync<BooksConnectionException>();
        config["Secrets:EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        config["SAAS_MODE"] = "true";
        (await Create().StatusAsync(default)).CanConfigure.Should().BeFalse();
        await configure.Should().ThrowAsync<BooksConnectionException>();
        config["SAAS_MODE"] = "false";
        config["QuickBooks:Enabled"] = "false";
        (await Create().StatusAsync(default)).CanConfigure.Should().BeFalse();
        await configure.Should().ThrowAsync<BooksConnectionException>();
        config["QuickBooks:Enabled"] = "true";
        await configure();
        db.ChangeTracker.Clear();
        var stored = await db.ProviderConnections.Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        stored.Should().NotContain(setup.ClientId).And.NotContain(setup.ClientSecret);
        (await Create().StatusAsync(default)).Sandbox.Should().BeFalse();
        var guest = new QuickBooksConnection(guestDb, other, config, intuit, TimeProvider.System);
        (await guest.StatusAsync(default)).Enabled.Should().BeFalse();
        await Create().DisconnectAsync(default);
        (await Create().StatusAsync(default)).Personal.Should().BeFalse();
        intuit.Calls.Should().Be(0);
    }

    [DockerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BindsSingleUseStateAndRotatingCredentialsToTheActingUser(bool recoverPosted)
    {
        await fixture.ResetAsync();
        var owner = TestTenantContext.New();
        var other = new TestTenantContext(owner.TenantId);
        using var intuit = new Intuit();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Secrets:EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["QuickBooks:Enabled"] = "true",
            ["QuickBooks:ClientId"] = "app",
            ["QuickBooks:ClientSecret"] = "secret",
            ["QuickBooks:RedirectUri"] = "https://flow.example/quickbooks/callback"
        }).Build();
        await using var db = fixture.CreateDbContext(owner);
        var connection = new QuickBooksConnection(db, owner, config, intuit, TimeProvider.System);
        var url = await connection.BeginAsync(default);
        var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;
        var callback = new QuickBooksCallback(state, "sample", "123");
        await using var guestDb = fixture.CreateDbContext(other);
        var guest = new QuickBooksConnection(guestDb, other, config, intuit, TimeProvider.System);
        (await guest.CompleteAsync(callback, default)).Should().BeFalse();
        (await connection.CompleteAsync(callback with { State = "invalid" }, default)).Should().BeFalse();
        intuit.Calls.Should().Be(0);
        (await connection.CompleteAsync(callback, default)).Should().BeTrue();
        db.ChangeTracker.Clear();
        (await connection.CompleteAsync(callback, default)).Should().BeFalse();
        (await guest.StatusAsync(default)).Company.Should().BeNull();
        var encrypted = await db.ProviderConnections.Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        encrypted.Should().NotContain("private-");
        await using var concurrentDb = fixture.CreateDbContext(owner);
        var concurrent = new QuickBooksConnection(concurrentDb, owner, config, intuit, TimeProvider.System);
        (await concurrent.StatusAsync(default)).Company.Should().Be("123");
        var grants = await Task.WhenAll(connection.AuthorizeAsync(default), concurrent.AuthorizeAsync(default));
        grants.Select(g => g.Token).Should().Equal("private-access-2", "private-access-2");
        intuit.Calls.Should().Be(2);
        db.ChangeTracker.Clear();
        (await connection.AuthorizeAsync(default)).Realm.Should().Be("123");
        var tenant = TenantId.From(owner.TenantId);
        var bank = Account.Create(tenant, "Checking", AccountType.Checking, Money.Zero("USD"), TimeProvider.System);
        db.Accounts.Add(bank);
        var date = new DateOnly(2026, 1, 2);
        var purchase = Transaction.RecordActual(tenant, bank.AccountId, new Money(15, "USD"), TransactionDirection.Debit,
            "Supplies", date, date, TransactionSource.Manual, TimeProvider.System);
        purchase.SetSplits([new TransactionSplit(new Money(10, "USD")), new TransactionSplit(new Money(5, "USD"))]);
        db.Transactions.Add(purchase);
        await db.SaveChangesAsync();
        var exchange = new QuickBooksExchange(db, owner, connection, intuit, TimeProvider.System, PassthroughFingerprintProtector.Instance);
        var selection = new BooksSelection(bank.Id, "10", date, date, false, "11", null, "sandbox:123");
        (await exchange.AccountsAsync(default)).Remote.Should().HaveCount(3);
        var incoming = (await exchange.PreviewAsync(selection, default)).Single();
        incoming.Amount.Should().Be(32);
        var import = new BooksApply(selection, [incoming.Key]);
        (await exchange.ApplyAsync(import, default)).Completed.Should().Be(1);
        db.ChangeTracker.Clear();
        (await exchange.ApplyAsync(import, default)).Skipped.Should().Be(1);
        (await db.Transactions.CountAsync()).Should().Be(2);
        var outgoing = (await exchange.PreviewAsync(selection with { Export = true }, default)).Single();
        outgoing.Amount.Should().Be(-15);
        var export = new BooksApply(selection with { Export = true }, [outgoing.Key]);
        (await exchange.ApplyAsync(export, default)).Completed.Should().Be(1);
        db.ChangeTracker.Clear();
        (await exchange.ApplyAsync(export, default)).Skipped.Should().Be(1);
        intuit.Posts.Should().Be(1);
        var savings = Account.Create(tenant, "Savings", AccountType.Savings, Money.Zero("USD"), TimeProvider.System);
        db.Accounts.Add(savings);
        var transfer = Guid.NewGuid();
        foreach (var account in new[] { bank, savings })
        {
            var leg = Transaction.RecordActual(tenant, account.AccountId, new Money(9, "USD"),
                account == bank ? TransactionDirection.Debit : TransactionDirection.Credit,
                "Move", date, date, TransactionSource.Manual, TimeProvider.System);
            leg.LinkTransfer(transfer);
            db.Transactions.Add(leg);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var send = selection with { Export = true, Transfers = new() { [savings.Id] = "12" } };
        var receive = send with { Account = savings.Id, Remote = "12" };
        (await exchange.PreviewAsync(receive, default)).Single().Allowed.Should().BeFalse();
        var key = (await exchange.PreviewAsync(send, default)).Single().Key;
        var move = new BooksApply(send, [key]);
        var first = await exchange.ApplyAsync(move, default);
        first.Should().Be(new BooksResult(0, 0, 1));
        db.ChangeTracker.Clear();
        if (recoverPosted)
        {
            intuit.ShowPosted = true;
            (await exchange.PreviewAsync(send, default)).Single().Allowed.Should().BeFalse();
            var pending = (await exchange.PreviewAsync(selection, default)).Single();
            var confirm = new BooksApply(selection, [pending.Key], pending.Matches!.Single().Key);
            (await exchange.ApplyAsync(confirm, default)).Completed.Should().Be(1);
        }
        else
        {
            (await exchange.ApplyAsync(move, default)).Completed.Should().Be(1);
        }
        db.ChangeTracker.Clear();
        (await exchange.PreviewAsync(receive, default)).Should().BeEmpty();
        (await exchange.PreviewAsync(send, default)).Should().BeEmpty();
        var imported = await db.Transactions.SingleAsync(t => t.Direction == TransactionDirection.Credit && t.TransferLinkId == null);
        imported.Splits.Select(p => p.Amount.Amount).Should().BeEquivalentTo([12m, 20m]);
        var manual = Transaction.RecordActual(tenant, bank.AccountId, new Money(42, "USD"), TransactionDirection.Debit,
            "Already here", date, date, TransactionSource.Manual, TimeProvider.System);
        db.Transactions.Add(manual);
        await db.SaveChangesAsync();
        intuit.IncludeAdditional = true;
        var review = await exchange.PreviewAsync(selection, default);
        var duplicate = review.Single(r => r.Amount == -42);
        duplicate.Matches.Should().ContainKey(manual.Id);
        var wrong = new BooksApply(selection, [duplicate.Key], purchase.Id);
        (await exchange.ApplyAsync(wrong, default)).Completed.Should().Be(0);
        (await exchange.ApplyAsync(wrong with { Match = manual.Id }, default)).Completed.Should().Be(1);
        (await db.Transactions.CountAsync()).Should().Be(5);
        foreach (var side in new[] { selection, receive with { Export = false } })
        {
            var row = (await exchange.PreviewAsync(side, default)).Single();
            (await exchange.ApplyAsync(new BooksApply(side, [row.Key]), default)).Completed.Should().Be(1);
            db.ChangeTracker.Clear();
        }
        var moved = (await db.Transactions.ToListAsync()).Where(t => t.Amount.Amount == 66).ToList();
        moved.Should().HaveCount(2);
        moved[0].TransferLinkId.Should().NotBeNull().And.Be(moved[1].TransferLinkId);
        await connection.DisconnectAsync(default);
        (await connection.StatusAsync(default)).Company.Should().BeNull();
        intuit.Calls.Should().Be(3);
    }
}
