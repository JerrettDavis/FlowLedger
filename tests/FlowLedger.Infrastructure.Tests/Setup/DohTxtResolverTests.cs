using System.Net;
using System.Text;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Setup;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Setup;

/// <summary>The DNS-over-HTTPS TXT resolver (#338) against a stubbed HttpClient: answer parsing, joined strings, no-such-name, failures.</summary>
public sealed class DohTxtResolverTests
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

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/dns-json") };

    private static (DohTxtResolver Resolver, Stub Stub) Build(Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        var stub = new Stub(reply);
        return (new DohTxtResolver(new HttpClient(stub) { BaseAddress = new Uri("https://doh.example.test/dns-query") }), stub);
    }

    [Fact]
    public async Task Txt_answers_are_returned_and_other_record_types_are_ignored()
    {
        var (resolver, stub) = Build(_ => Json("""{"Status":0,"Answer":[{"name":"x","type":5,"data":"alias.example."},{"name":"x","type":16,"data":"\"v=spf1 include:a.example ~all\""}]}"""));

        var txt = await resolver.LookupTxtAsync("flow.example.test", default);

        txt.Should().Equal("v=spf1 include:a.example ~all");
        stub.Requests.Single().RequestUri!.Query.Should().Contain("name=flow.example.test").And.Contain("type=TXT");
        stub.Requests.Single().Headers.Accept.ToString().Should().Contain("application/dns-json");
    }

    [Fact]
    public async Task A_long_record_split_into_several_quoted_strings_is_joined()
    {
        var (resolver, _) = Build(_ => Json("""{"Status":0,"Answer":[{"type":16,"data":"\"k=rsa; p=AAAA\" \"BBBB\" \"CCCC\""}]}"""));

        (await resolver.LookupTxtAsync("s._domainkey.flow.example.test", default)).Should().Equal("k=rsa; p=AAAABBBBCCCC");
    }

    [Fact]
    public async Task No_such_name_or_no_answer_is_an_empty_list()
    {
        (await Build(_ => Json("""{"Status":3}""")).Resolver.LookupTxtAsync("nope.example.test", default)).Should().BeEmpty();
        (await Build(_ => Json("""{"Status":0}""")).Resolver.LookupTxtAsync("empty.example.test", default)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_resolver_failure_or_http_error_is_an_actionable_probe_error()
    {
        var servfail = Build(_ => Json("""{"Status":2}"""));
        (await FluentActions.Awaiting(() => servfail.Resolver.LookupTxtAsync("x.example.test", default)).Should().ThrowAsync<SetupProbeException>()).WithMessage("*could not answer*");

        var http500 = Build(_ => Json("{}", HttpStatusCode.InternalServerError));
        (await FluentActions.Awaiting(() => http500.Resolver.LookupTxtAsync("x.example.test", default)).Should().ThrowAsync<SetupProbeException>()).WithMessage("*HTTP 500*");
    }

    [Fact]
    public async Task A_network_failure_names_the_override_setting()
    {
        var resolver = new DohTxtResolver(new HttpClient(new Throwing()) { BaseAddress = new Uri("https://doh.example.test/dns-query") });

        (await FluentActions.Awaiting(() => resolver.LookupTxtAsync("x.example.test", default)).Should().ThrowAsync<SetupProbeException>()).WithMessage("*Setup__Dns__DohUrl*");
    }

    [Fact]
    public async Task The_name_is_url_escaped()
    {
        var (resolver, stub) = Build(_ => Json("""{"Status":3}"""));

        await resolver.LookupTxtAsync("a&b=c.example.test", default);

        stub.Requests.Single().RequestUri!.Query.Should().Contain("name=a%26b%3Dc.example.test");
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("down");
    }
}
