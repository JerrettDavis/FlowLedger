using System.Net;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Setup;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Setup;

/// <summary>The SimpleFIN and MX probes (#312) against a stubbed HttpClient: read-only verbs, credentials only in the Authorization header, actionable errors.</summary>
public sealed class SetupProviderProbeTests
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(reply(request));
        }
    }

    private sealed class Throwing(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
    }

    private static string BasicOf(HttpRequestMessage request) =>
        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!));

    [Fact]
    public async Task SimpleFin_sends_one_balances_only_GET_with_the_credentials_in_the_header_not_the_url()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await new SimpleFinProbe(new HttpClient(stub)).ProbeAsync("https://user123:pa%24s@bridge.example.test/simplefin", default);

        var request = stub.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.ToString().Should().Be("https://bridge.example.test/simplefin/accounts?balances-only=1");
        request.RequestUri.UserInfo.Should().BeEmpty();
        request.Headers.Authorization!.Scheme.Should().Be("Basic");
        BasicOf(request).Should().Be("user123:pa$s");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "rejected the access URL")]
    [InlineData(HttpStatusCode.Forbidden, "rejected the access URL")]
    [InlineData(HttpStatusCode.PaymentRequired, "402")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate limiting")]
    [InlineData(HttpStatusCode.BadGateway, "HTTP 502")]
    public async Task SimpleFin_maps_failures_to_actionable_messages_that_never_repeat_the_credentials(HttpStatusCode status, string expected)
    {
        var probe = new SimpleFinProbe(new HttpClient(new Stub(_ => new HttpResponseMessage(status))));

        var act = () => probe.ProbeAsync("https://user123:pass456@bridge.example.test/simplefin", default);

        var ex = (await act.Should().ThrowAsync<SetupProbeException>()).Which;
        ex.Message.Should().Contain(expected).And.NotContain("pass456").And.NotContain("user123");
    }

    [Fact]
    public async Task SimpleFin_reports_an_unreachable_bridge_without_the_url()
    {
        var probe = new SimpleFinProbe(new HttpClient(new Throwing(new HttpRequestException("connection refused"))));

        var act = () => probe.ProbeAsync("https://user123:pass456@bridge.example.test/simplefin", default);

        var ex = (await act.Should().ThrowAsync<SetupProbeException>()).Which;
        ex.Message.Should().Contain("Could not reach SimpleFIN").And.NotContain("pass456");
    }

    [Fact]
    public async Task SimpleFin_surfaces_a_timeout_as_unreachable_but_lets_caller_cancellation_through()
    {
        var timeout = new SimpleFinProbe(new HttpClient(new Throwing(new TaskCanceledException("timed out"))));
        await FluentActions.Awaiting(() => timeout.ProbeAsync("https://u:p@bridge.example.test/s", default)).Should().ThrowAsync<SetupProbeException>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelled = new SimpleFinProbe(new HttpClient(new Throwing(new TaskCanceledException("cancelled", null, cts.Token))));
        await FluentActions.Awaiting(() => cancelled.ProbeAsync("https://u:p@bridge.example.test/s", cts.Token)).Should().ThrowAsync<TaskCanceledException>();
    }

    [Theory]
    [InlineData("sandbox", "https://int-api.mx.com/users?records_per_page=1")]
    [InlineData("production", "https://api.mx.com/users?records_per_page=1")]
    public async Task Mx_sends_one_read_only_GET_to_the_environment_host_with_basic_auth_and_the_vendor_accept_header(string environment, string expectedUrl)
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await new MxProbe(new HttpClient(stub)).ProbeAsync(environment, "client-1", "key-1", default);

        var request = stub.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.ToString().Should().Be(expectedUrl);
        BasicOf(request).Should().Be("client-1:key-1");
        request.Headers.Accept.Should().ContainSingle(a => a.MediaType == "application/vnd.mx.api.v1+json");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "rejected the client id")]
    [InlineData(HttpStatusCode.Forbidden, "may not list users")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate limiting")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Mx_maps_failures_to_actionable_messages_that_never_repeat_the_key(HttpStatusCode status, string expected)
    {
        var probe = new MxProbe(new HttpClient(new Stub(_ => new HttpResponseMessage(status))));

        var act = () => probe.ProbeAsync("sandbox", "client-1", "secret-key-9", default);

        var ex = (await act.Should().ThrowAsync<SetupProbeException>()).Which;
        ex.Message.Should().Contain(expected).And.NotContain("secret-key-9");
    }

    [Fact]
    public async Task Mx_reports_an_unreachable_host()
    {
        var probe = new MxProbe(new HttpClient(new Throwing(new HttpRequestException("dns"))));

        var act = () => probe.ProbeAsync("production", "c", "k", default);

        (await act.Should().ThrowAsync<SetupProbeException>()).Which.Message.Should().Contain("api.mx.com");
    }
}
