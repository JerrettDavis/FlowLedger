using System.Net;
using System.Text;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.SimpleFin;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.SimpleFin;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure.Tests.Sync;

[Collection("Integration")]
public sealed class SimpleFinBridgeStoreTests(IntegrationTestFixture fixture)
{
    private const string Legacy = "https://first:pass@bridge.simplefin.org/simplefin";
    private const string Second = "https://second:pass@bridge.simplefin.org/simplefin";
    private const string Third = "https://third:pass@bridge.simplefin.org/simplefin";

    private sealed class Clients : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Logins { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Logins.Add(Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Split(':')[0]);
            const string body = """
                {"errors":[],"accounts":[{"org":{"id":"bank"},"id":"a","name":"Savings","currency":"USD","balance":"10","transactions":[]}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [DockerFact]
    public async Task MigratesOnceSeparatesOwnersAndRejectsOtherTenants()
    {
        await fixture.ResetAsync();
        var home = new TestTenantContext(TenancySettings.DefaultLegacyTenantId);
        var other = TestTenantContext.New();
        var member = Guid.NewGuid();
        var host = new HostDb(fixture.ConnectionString);
        await using (var directory = host.Create())
        {
            foreach (var (user, tenant) in new[] { (home.UserId, home.TenantId), (member, home.TenantId), (other.UserId, other.TenantId) })
            {
                directory.AppUsers.Add(AppUserRecord.Create(user, "test", user.ToString(), null, null, tenant, true, TenantRole.Owner));
            }

            await directory.SaveChangesAsync();
        }

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SimpleFin:AccessUrl"] = Legacy,
            ["SimpleFin:Enabled"] = "true",
            ["Secrets:EncryptionKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
        }).Build();
        await using var db = fixture.CreateDbContext(home);
        await using var guestDb = fixture.CreateDbContext(other);
        SimpleFinBridgeStore Store(FlowLedgerDbContext context, TestTenantContext tenant) =>
            new(context, new EfUserDirectory(host, TenancySettings.Legacy(cfg)), tenant, cfg, TestClock.Provider, NullLogger<SimpleFinBridgeStore>.Instance);
        var store = Store(db, home);
        var guest = Store(guestDb, other);
        (await guest.ReadAsync(default)).Should().BeEmpty();
        (await guest.ConnectAsync(member, Third, default)).Should().BeFalse();
        (await guest.ConnectAsync(null, Third, default)).Should().BeFalse();
        (await store.ReadAsync(default)).Should().ContainSingle().Which.Url.Should().Be(Legacy);
        var sealedValue = await db.ProviderConnections.Select(r => EF.Property<string>(r, "BridgeSecrets")).SingleAsync();
        sealedValue.Should().StartWith("v2:").And.NotContain("pass");
        cfg["SimpleFin:AccessUrl"] = null;
        db.ChangeTracker.Clear();
        (await store.ConnectAsync(member, Second, default)).Should().BeTrue();
        (await guest.ConnectAsync(other.UserId, Third, default)).Should().BeTrue();
        using var clients = new Clients();
        TenantSimpleFinProvider Provider(SimpleFinBridgeStore links, TestTenantContext tenant) =>
            new(links, tenant, clients, new OptionsFactory<SimpleFinOptions>([], []), NullLogger<SimpleFinFinancialDataProvider>.Instance, TestClock.Provider);
        var accounts = await Provider(store, home).GetAccountsAsync("simplefin");
        accounts.Select(a => a.ProviderId).Should().OnlyHaveUniqueItems().And.Contain("bank:a");
        clients.Logins.Should().BeEquivalentTo("first", "second");
        clients.Logins.Clear();
        await Provider(guest, other).GetAccountsAsync("simplefin");
        clients.Logins.Should().Equal("third");
        (await store.ConnectAsync(home.UserId, Third, default)).Should().BeTrue();
        (await store.ReadAsync(default)).Select(b => b.Url).Should().BeEquivalentTo(Second, Third);
    }
}
