using System.Net;
using System.Text;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Setup;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Setup;

/// <summary>
/// The OIDC discovery, Quiltt reachability and Turnstile probes (#338, #308) against a stubbed HttpClient. Nothing here reaches a provider; the Turnstile secret
/// is Cloudflare's documented always-pass TEST secret, never a real one.
/// </summary>
public sealed class SetupLiveProbeTests
{
    private const string CloudflareAlwaysPassTestSecret = "1x0000000000000000000000000000000AA";
    private const string CloudflareAlwaysFailTestSecret = "2x0000000000000000000000000000000AA";

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            return reply(request);
        }
    }

    private sealed class Throwing(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Discovery_makes_one_anonymous_get_and_reads_issuer_and_endpoints()
    {
        var stub = new Stub(_ => Json("""{"issuer":"https://accounts.google.com","authorization_endpoint":"https://a.example/auth","token_endpoint":"https://a.example/token"}"""));

        var metadata = await new OidcDiscoveryProbe(new HttpClient(stub)).FetchAsync("https://accounts.google.com/.well-known/openid-configuration", default);

        metadata.Should().Be(new OidcMetadata("https://accounts.google.com", "https://a.example/auth", "https://a.example/token"));
        var request = stub.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData("http://accounts.google.com/.well-known/openid-configuration")]
    [InlineData("not a url")]
    public async Task Discovery_refuses_anything_but_an_https_url_without_making_a_call(string url)
    {
        var stub = new Stub(_ => Json("{}"));

        var act = () => new OidcDiscoveryProbe(new HttpClient(stub)).FetchAsync(url, default);

        await act.Should().ThrowAsync<SetupProbeException>();
        stub.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_maps_http_errors_bad_json_missing_issuer_and_network_failures_to_actionable_messages()
    {
        const string url = "https://appleid.apple.com/.well-known/openid-configuration";

        var http500 = () => new OidcDiscoveryProbe(new HttpClient(new Stub(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)))).FetchAsync(url, default);
        var notJson = () => new OidcDiscoveryProbe(new HttpClient(new Stub(_ => Json("<html>")))).FetchAsync(url, default);
        var noIssuer = () => new OidcDiscoveryProbe(new HttpClient(new Stub(_ => Json("""{"token_endpoint":"x"}""")))).FetchAsync(url, default);
        var offline = () => new OidcDiscoveryProbe(new HttpClient(new Throwing(new HttpRequestException("refused")))).FetchAsync(url, default);

        (await http500.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("HTTP 502");
        (await notJson.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("not valid JSON");
        (await noIssuer.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("no issuer");
        (await offline.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("Could not reach appleid.apple.com");
    }

    [Fact]
    public async Task Discovery_ignores_an_oversized_document()
    {
        var huge = "{\"issuer\":\"x\",\"pad\":\"" + new string('a', 300 * 1024) + "\"}";

        var act = () => new OidcDiscoveryProbe(new HttpClient(new Stub(_ => Json(huge)))).FetchAsync("https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration", default);

        (await act.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("unexpectedly large");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Quiltt_probe_sends_one_anonymous_request_with_no_credential_and_treats_any_non_5xx_as_reachable(HttpStatusCode status)
    {
        var stub = new Stub(_ => new HttpResponseMessage(status));

        await new QuilttProbe(new HttpClient(stub)).ProbeAsync(default);

        var request = stub.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://api.quiltt.io/v1/graphql");
        request.Headers.Authorization.Should().BeNull();
        request.Headers.Contains("Cookie").Should().BeFalse();
        stub.Bodies.Single().Should().Be("{\"query\":\"{ __typename }\"}");
    }

    [Fact]
    public async Task Quiltt_probe_reports_a_server_error_and_an_unreachable_host()
    {
        var down = () => new QuilttProbe(new HttpClient(new Stub(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))).ProbeAsync(default);
        var offline = () => new QuilttProbe(new HttpClient(new Throwing(new HttpRequestException("refused")))).ProbeAsync(default);

        (await down.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("HTTP 503");
        (await offline.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("api.quiltt.io");
    }

    [Fact]
    public async Task Turnstile_probe_accepts_cloudflares_always_pass_test_secret_and_rejects_an_invalid_secret()
    {
        var stub = new Stub(request =>
        {
            var body = request.Content!.ReadAsStringAsync().Result;
            return body.Contains(CloudflareAlwaysPassTestSecret, StringComparison.Ordinal)
                ? Json("""{"success":true,"error-codes":[]}""")
                : Json("""{"success":false,"error-codes":["invalid-input-secret"]}""");
        });
        var probe = new TurnstileProbe(new HttpClient(stub) { BaseAddress = new Uri("https://challenges.cloudflare.com/") });

        (await probe.SecretAcceptedAsync(CloudflareAlwaysPassTestSecret, default)).Should().BeTrue();
        (await probe.SecretAcceptedAsync("a-wrong-secret", default)).Should().BeFalse();

        stub.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/turnstile/v0/siteverify");
        stub.Bodies.Should().OnlyContain(b => b.Contains("response=flowledger-setup-probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Turnstile_probe_does_not_mistake_a_bad_token_for_a_bad_secret_and_never_puts_the_secret_in_an_error()
    {
        var badToken = new TurnstileProbe(new HttpClient(new Stub(_ => Json("""{"success":false,"error-codes":["invalid-input-response"]}"""))) { BaseAddress = new Uri("https://challenges.cloudflare.com/") });
        var offline = new TurnstileProbe(new HttpClient(new Throwing(new HttpRequestException("refused"))) { BaseAddress = new Uri("https://challenges.cloudflare.com/") });

        (await badToken.SecretAcceptedAsync(CloudflareAlwaysFailTestSecret, default)).Should().BeTrue("Cloudflare recognised the secret and only objected to the dummy token");
        var ex = (await FluentActions.Awaiting(() => offline.SecretAcceptedAsync("REAL-LOOKING-SECRET-123", default)).Should().ThrowAsync<SetupProbeException>()).Which;
        ex.Message.Should().NotContain("REAL-LOOKING-SECRET-123");
    }
}
