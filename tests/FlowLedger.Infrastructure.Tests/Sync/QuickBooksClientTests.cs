using System.Net;
using System.Text;
using FlowLedger.Infrastructure.QuickBooks;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Sync;

public sealed class QuickBooksClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<string>> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => new(HttpStatusCode.OK) { Content = new StringContent(await reply(request), Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task ReadsAllPagesWithinDateRange()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            request.Headers.Authorization!.ToString().Should().Be("Bearer token");
            request.RequestUri!.Host.Should().Be("sandbox-quickbooks.api.intuit.com");
            Uri.UnescapeDataString(request.RequestUri.Query).Should().Contain(
                $"SELECT * FROM Deposit WHERE TxnDate >= '2026-01-01' AND TxnDate <= '2026-02-01' STARTPOSITION {1 + calls * 500} MAXRESULTS 500");
            var rows = string.Join(",", Enumerable.Repeat("{}", calls++ == 0 ? 500 : 1));
            return Task.FromResult("""{"QueryResponse":{"Deposit":[""" + rows + "]}}");
        }));
        var client = new QuickBooksClient(http, true);
        var count = 0;
        await foreach (var _ in client.QueryAsync("123", "token", QuickBooksEntity.Deposit,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 1), CancellationToken.None))
        {
            count++;
        }
        count.Should().Be(501);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task PreservesPayloadCasingAndRequestId()
    {
        var id = Guid.NewGuid();
        using var http = new HttpClient(new Handler(async request =>
        {
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsoluteUri.Should().StartWith($"https://quickbooks.api.intuit.com/v3/company/123/purchase?requestid={id:N}&");
            (await request.Content!.ReadAsStringAsync()).Should().Be("""{"TotalAmt":25}""");
            return """{"Purchase":{"Id":"42"}}""";
        }));
        var client = new QuickBooksClient(http, false);
        (await client.CreateAsync("123", "token", QuickBooksEntity.Purchase, new { TotalAmt = 25 }, id, CancellationToken.None))
            .Should().Be("42");
    }

    [Fact]
    public async Task RejectsFaultEvenOnHttpSuccess()
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult("""{"Fault":{"Detail":"private"}}""")));
        var client = new QuickBooksClient(http, true);
        var act = () => client.CreateAsync("123", "token", QuickBooksEntity.Transfer, new { Amount = 1 }, Guid.NewGuid(), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("QuickBooks rejected the request.");
    }
}
