using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlowLedger.TestSupport.Builders;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

public sealed class QuickBooksApiFactory : FlowLedgerApiFactory
{
    public int Purchases { get; private set; }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Secrets:EncryptionKey", Convert.ToBase64String(new byte[32]));
        builder.ConfigureServices(services => services.AddHttpClient("quickbooks-online")
            .ConfigurePrimaryHttpMessageHandler(() => new Handler(this)));
    }

    private sealed class Handler(QuickBooksApiFactory factory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            if (request.RequestUri.AbsolutePath.EndsWith("/purchase", StringComparison.Ordinal))
            {
                request.Method.Should().Be(HttpMethod.Post);
                request.RequestUri.Host.Should().Be("sandbox-quickbooks.api.intuit.com");
                request.Headers.Authorization!.Parameter.Should().Be("private-token");
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                body.GetProperty("AccountRef").GetProperty("value").GetString().Should().Be("1");
                body.GetProperty("TotalAmt").GetDecimal().Should().Be(50);
                body.GetProperty("Line")[0].GetProperty("AccountBasedExpenseLineDetail").GetProperty("AccountRef").GetProperty("value").GetString().Should().Be("3");
                factory.Purchases++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Purchase":{"Id":"5"}}""", Encoding.UTF8, "application/json")
                };
            }
            var json = request.RequestUri.Host switch
            {
                "oauth.platform.intuit.com" => """{"access_token":"private-token","refresh_token":"private-refresh","expires_in":3600}""",
                "sandbox-quickbooks.api.intuit.com" when request.RequestUri.AbsolutePath.EndsWith("/preferences", StringComparison.Ordinal) =>
                    """{"Preferences":{"CurrencyPrefs":{"HomeCurrency":{"value":"USD"}}}}""",
                "sandbox-quickbooks.api.intuit.com" when query.Contains("FROM Account ", StringComparison.Ordinal) =>
                    """{"QueryResponse":{"Account":[{"Id":"1","FullyQualifiedName":"Checking","AccountType":"Bank","CurrencyRef":{"value":"USD"}},{"Id":"3","FullyQualifiedName":"Office","AccountType":"Expense"}]}}""",
                "sandbox-quickbooks.api.intuit.com" when query.Contains("FROM Deposit ", StringComparison.Ordinal) =>
                    """{"QueryResponse":{"Deposit":[{"Id":"2","DepositToAccountRef":{"value":"1"},"TxnDate":"2026-03-05","TotalAmt":23,"CurrencyRef":{"value":"USD"}}]}}""",
                "sandbox-quickbooks.api.intuit.com" when factory.Purchases > 0 && query.Contains("FROM Purchase ", StringComparison.Ordinal) =>
                    """{"QueryResponse":{"Purchase":[{"Id":"5","AccountRef":{"value":"1"},"TxnDate":"2026-03-07","TotalAmt":50,"CurrencyRef":{"value":"USD"}}]}}""",
                "sandbox-quickbooks.api.intuit.com" => """{"QueryResponse":{}}""",
                _ => throw new InvalidOperationException()
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}

[Collection("ApiIntegration")]
public sealed class QuickBooksEndpointTests(QuickBooksApiFactory factory) : IClassFixture<QuickBooksApiFactory>
{
    [Fact]
    public async Task AuthenticatedTenantCanImportAndExportWithoutEchoingOrDuplicatingEntries()
    {
        const string path = "/api/integrations/quickbooks/";
        await factory.ResetAsync();
        using var client = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var other = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var account = await client.PostAsJsonAsync("/api/accounts", CreateAccountRequestBuilder.A().Named("Test bank").StartingAt(0m).Build());
        account.EnsureSuccessStatusCode();
        var initial = await client.GetFromJsonAsync<JsonElement>(path + "status");
        initial.GetProperty("enabled").GetBoolean().Should().BeFalse();
        initial.GetProperty("canConfigure").GetBoolean().Should().BeTrue();
        var app = new { clientId = "sample", clientSecret = "sample-secret", redirectUri = "https://flow.example/quickbooks/callback", sandbox = true };
        using var invalidSetup = await client.PostAsJsonAsync(path + "setup", app with { sandbox = false, redirectUri = "http://localhost/quickbooks/callback" });
        invalidSetup.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var setup = await client.PostAsJsonAsync(path + "setup", app);
        setup.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetStringAsync(path + "status")).Should().Contain("\"personal\":true").And.NotContain("sample");
        using var denied = await other.PostAsync(path + "connect", null);
        denied.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var start = await client.PostAsync(path + "connect", null);
        var url = (await start.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        url.Should().Contain("client_id=sample").And.NotContain("sample-secret");
        System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["redirect_uri"].Should().Be(app.redirectUri);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["state"];
        var callback = new { state, code = "sample", realmId = "101" };
        using var wrong = await other.PostAsJsonAsync(path + "callback", callback);
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var connected = await client.PostAsJsonAsync(path + "callback", callback);
        connected.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var replacement = await client.PostAsJsonAsync(path + "setup", app);
        replacement.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetStringAsync(path + "status")).Should().Contain("101").And.NotContain("private-");
        var accounts = await client.GetFromJsonAsync<JsonElement>(path + "accounts");
        var id = accounts.GetProperty("local").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "Test bank").GetProperty("id").GetString();
        var selection = new { account = id, remote = "1", from = "2026-03-01", through = "2026-03-31", export = false, company = "sandbox:101" };
        using var preview = await client.PostAsJsonAsync(path + "preview", selection);
        var row = (await preview.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        var keys = new[] { row.GetProperty("key").GetString() };
        var isolated = await other.GetFromJsonAsync<JsonElement>(path + "status");
        isolated.GetProperty("enabled").GetBoolean().Should().BeFalse();
        using var otherSetup = await other.PostAsJsonAsync(path + "setup", app with { clientId = "another-app" });
        otherSetup.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var otherAccounts = await other.GetAsync(path + "accounts");
        otherAccounts.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var otherPreview = await other.PostAsJsonAsync(path + "preview", selection);
        otherPreview.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var otherApply = await other.PostAsJsonAsync(path + "apply", new { selection, keys });
        otherApply.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var otherDisconnect = await other.PostAsync(path + "disconnect", null);
        otherDisconnect.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetStringAsync(path + "status")).Should().Contain("101");
        foreach (var count in new[] { 1, 0 })
        {
            using var apply = await client.PostAsJsonAsync(path + "apply", new { selection, keys });
            (await apply.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completed").GetInt32().Should().Be(count);
        }
        using var invalid = await client.PostAsJsonAsync(path + "preview", selection with { remote = "3" });
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await invalid.Content.ReadAsStringAsync()).Should().Contain("compatible accounts").And.NotContain("private-token");
        var expense = CreateTransactionRequestBuilder.A().OnAccount(Guid.Parse(id!)).WithAmount(50m)
            .Described("Office supplies").On(new DateOnly(2026, 3, 7)).Build();
        using var local = await client.PostAsJsonAsync("/api/transactions", expense);
        local.EnsureSuccessStatusCode();
        var export = new { selection.account, selection.remote, selection.from, selection.through, export = true, selection.company, expense = "3" };
        using var pending = await client.PostAsJsonAsync(path + "preview", export);
        (await pending.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength().Should().Be(0);
        var postedExpense = CreateTransactionRequestBuilder.A().OnAccount(Guid.Parse(id!)).WithAmount(50m)
            .Described("Posted supplies").On(new DateOnly(2026, 3, 7)).PostedOn(new DateOnly(2026, 3, 7)).Build();
        using var posted = await client.PostAsJsonAsync("/api/transactions", postedExpense);
        posted.EnsureSuccessStatusCode();
        using var outgoing = await client.PostAsJsonAsync(path + "preview", export);
        var purchase = (await outgoing.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
        purchase.GetProperty("allowed").GetBoolean().Should().BeTrue();
        var request = new { selection = export, keys = new[] { purchase.GetProperty("key").GetString() } };
        foreach (var count in new[] { 1, 0 })
        {
            using var response = await client.PostAsJsonAsync(path + "apply", request);
            (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completed").GetInt32().Should().Be(count);
        }
        factory.Purchases.Should().Be(1);
        using var incoming = await client.PostAsJsonAsync(path + "preview", selection);
        (await incoming.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength().Should().Be(0);
    }
}
