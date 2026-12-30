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
            const string body = """
                {"errors":[],"accounts":[{"org":{"id":"org"},"id":"a1","name":"Savings","currency":"USD","balance":"10","transactions":[]}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}

[Collection("ApiIntegration")]
public sealed class SimpleFinOnboardingTests(SimpleFinApiFactory factory)
{
    private sealed record Resolved(Guid UserId, Guid TenantId, bool Created);

    [Fact]
    public async Task NewLoginCanChooseSaveAndSyncOnlyItsOwnBridge()
    {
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
        using var sync = await client.PostAsync("/api/sync", null);
        sync.StatusCode.Should().Be(HttpStatusCode.OK, await sync.Content.ReadAsStringAsync());
        factory.Requests.Should().Equal("new");
        (await client.GetStringAsync("/api/accounts")).Should().Contain("Savings");
        (await bootstrap.GetStringAsync("/api/accounts")).Should().NotContain("Savings");
    }
}
