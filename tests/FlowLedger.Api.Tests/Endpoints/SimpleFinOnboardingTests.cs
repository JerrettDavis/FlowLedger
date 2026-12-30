using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

public sealed class SimpleFinApiFactory : FlowLedgerApiFactory
{
    public List<string> Requests { get; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("SimpleFin:Enabled", "true");
        builder.UseSetting("SimpleFin:AccessUrl", "https://legacy:p@bridge.simplefin.org/simplefin");
        builder.UseSetting("Secrets:EncryptionKey", Convert.ToBase64String(new byte[32]));
        builder.UseSetting("Auth:SignUp:Mode", "Open");
        builder.ConfigureServices(services => services.AddHttpClient("SimpleFinFinancialDataProvider")
            .ConfigurePrimaryHttpMessageHandler(() => new Handler(this)));
    }

    private sealed class Handler(SimpleFinApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            factory.Requests.Add(Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Split(':')[0]);
            var now = factory.ServerNow;
            var body = $$$"""
                {"errors":[],"accounts":[{"org":{"id":"org"},"id":"a1","name":"Savings","currency":"USD","balance":"10","transactions":[
                {"id":"t1","description":"SHAREDRECENT","amount":"-1","posted":{{{now.AddDays(-2).ToUnixTimeSeconds()}}}},
                {"id":"t2","description":"PRIVATEOLD","amount":"-2","posted":{{{now.AddDays(-44).ToUnixTimeSeconds()}}}}]},
                {"org":{"id":"org"},"id":"a2","name":"Private Checking","currency":"USD","balance":"20","transactions":[]}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}

[Collection("ApiIntegration")]
public sealed class SimpleFinOnboardingTests(SimpleFinApiFactory factory)
{
    private sealed record Resolved(Guid UserId, Guid TenantId, bool Created);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Joining_before_or_after_connecting_shares_only_chosen_accounts_and_dates(bool connected)
    {
        using var bootstrap = factory.CreateAuthenticatedClient();
        async Task<Resolved> CreateLogin()
        {
            using var result = await bootstrap.PostAsJsonAsync("/api/users/resolve", new
            {
                issuer = "https://idp.test",
                subject = Guid.NewGuid().ToString(),
                emailVerified = true,
            });
            return (await result.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Resolved>())!;
        }

        var owner = await CreateLogin();
        var sam = await CreateLogin();
        using var home = factory.CreateAuthenticatedClient(owner.TenantId);
        home.DefaultRequestHeaders.Add("X-Login-Id", owner.UserId.ToString());
        using var source = factory.CreateAuthenticatedClient(sam.TenantId);
        source.DefaultRequestHeaders.Add("X-Login-Id", sam.UserId.ToString());
        using var joined = factory.CreateAuthenticatedClient(owner.TenantId);
        joined.DefaultRequestHeaders.Add("X-Login-Id", sam.UserId.ToString());
        const string path = "/api/integrations/simplefin";
        const string credential = "https://personal:p@bridge.simplefin.org/simplefin";
        using var invite = await home.PostAsync("/api/users/link-code", null);
        var code = (await invite.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("code").GetString();
        if (connected)
        {
            (await source.PostAsJsonAsync(path, new { credential })).EnsureSuccessStatusCode();
            (await source.PostAsync("/api/sync", null)).EnsureSuccessStatusCode();
            (await source.GetStringAsync("/api/accounts")).Should().Contain("Private Checking");
        }
        else
        {
            (await source.PostAsJsonAsync("/api/users/link", new { userId = sam.UserId, code })).EnsureSuccessStatusCode();
        }

        var client = connected ? source : joined;
        using var forged = factory.CreateAuthenticatedClient(Guid.NewGuid());
        forged.DefaultRequestHeaders.Add("X-Login-Id", sam.UserId.ToString());
        (await forged.PostAsJsonAsync(path + "/preview", new { credential })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var result = await client.PostAsJsonAsync(path + "/preview", new { credential = connected ? "" : credential });
        var preview = await result.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        preview.ToString().Should().NotContain("https://");
        var previewId = preview.GetProperty("previewId").GetGuid();
        var id = preview.GetProperty("accounts")[0].GetProperty("id").GetString();
        var from = DateOnly.FromDateTime(factory.ServerNow.UtcDateTime).AddDays(-30);
        var sharing = new { previewId, accounts = new[] { id }, from };
        (await home.PostAsJsonAsync(path + "/select", sharing)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        if (connected)
        {
            (await source.PostAsJsonAsync("/api/users/link", new { userId = sam.UserId, code = "wrong", sharing })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await source.PostAsJsonAsync("/api/users/link", new { userId = sam.UserId, code, sharing })).EnsureSuccessStatusCode();
        }
        else
        {
            (await joined.PostAsJsonAsync(path + "/select", sharing)).EnsureSuccessStatusCode();
        }

        (await home.PostAsync("/api/sync", null)).EnsureSuccessStatusCode();
        (await home.GetStringAsync("/api/accounts")).Should().Contain("Savings").And.NotContain("Private Checking");
        (await home.GetStringAsync("/api/transactions")).Should().Contain("SHAREDRECENT").And.NotContain("PRIVATEOLD");
    }

    [Fact]
    public async Task NewLoginCanChooseSaveAndSyncOnlyItsOwnBridge()
    {
        factory.Requests.Clear();
        using var bootstrap = factory.CreateAuthenticatedClient();
        using var resolve = await bootstrap.PostAsJsonAsync("/api/users/resolve", new
        {
            issuer = "https://idp.test",
            subject = Guid.NewGuid().ToString(),
            email = "new@example.com",
            emailVerified = true,
        });
        var user = (await resolve.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Resolved>())!;
        user.Created.Should().BeTrue();
        user.TenantId.Should().NotBe(FlowLedgerApiFactory.DemoTenantId);
        using var client = factory.CreateAuthenticatedClient(user.TenantId);
        (await client.GetStringAsync("/api/integrations/link-options")).Should().Contain("personal-bridge");
        (await client.GetStringAsync("/api/sync/status")).Should().Contain("\"needsBankSetup\":true");
        const string connect = "/api/integrations/simplefin";
        var payload = new { credential = "https://new:p@bridge.simplefin.org/simplefin" };
        using var denied = await client.PostAsJsonAsync(connect, payload);
        denied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var unrelated = factory.CreateAuthenticatedClient(Guid.NewGuid());
        unrelated.DefaultRequestHeaders.Add("X-Login-Id", user.UserId.ToString());
        using var forged = await unrelated.PostAsJsonAsync(connect, payload);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        client.DefaultRequestHeaders.Add("X-Login-Id", user.UserId.ToString());
        using var saved = await client.PostAsJsonAsync(connect, payload);
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetStringAsync("/api/sync/status")).Should().Contain("\"needsBankSetup\":false");
        using var sync = await client.PostAsync("/api/sync", null);
        sync.StatusCode.Should().Be(HttpStatusCode.OK, await sync.Content.ReadAsStringAsync());
        factory.Requests.Should().Equal("new");
        (await client.GetStringAsync("/api/accounts")).Should().Contain("Savings");
        (await bootstrap.GetStringAsync("/api/accounts")).Should().NotContain("Savings");
    }
}
