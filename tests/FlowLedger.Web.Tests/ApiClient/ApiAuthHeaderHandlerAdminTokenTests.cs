using FlowLedger.Web.ApiClient;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.ApiClient;

/// <summary>The web app's server-side client must be able to satisfy the data-admin gate on the wizard's key and erasure routes (#338), and must not send the key anywhere else.</summary>
public sealed class ApiAuthHeaderHandlerAdminTokenTests
{
    private const string AdminKey = "admin-key-0123456789abcdef0123456789abcdef";

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Seen { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    private static async Task<HttpRequestMessage> SendAsync(string path)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataAdmin:Key"] = AdminKey }).Build();
        var inner = new Capture();
        var handler = new ApiAuthHeaderHandler(Options.Create(new ApiAuthOptions { Key = "k" }), new FlowLedger.Web.Auth.OidcOptions(), config) { InnerHandler = inner };
        using var invoker = new HttpMessageInvoker(handler);
        await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Post, "http://api.test" + path), default);
        return inner.Seen!;
    }

    [Theory]
    [InlineData("/api/setup/rehearsals/escrow/prove", true)]
    [InlineData("/api/setup/rehearsals/duplicates/remove", true)]
    [InlineData("/api/data/backup-now", true)]
    [InlineData("/api/setup", false)]
    [InlineData("/api/setup/steps/stripe", false)]
    public async Task The_admin_token_is_sent_only_to_the_gated_routes(string path, bool sent)
    {
        var request = await SendAsync(path);

        request.Headers.TryGetValues("X-Admin-Token", out var values).Should().Be(sent);
        if (sent)
        {
            values!.Single().Should().Be(AdminKey);
        }
    }
}
