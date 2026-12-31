using System.Net;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace FlowLedger.Integrations.SimpleFin;

/// <summary>
/// Timeout and retry policy of the SimpleFIN HttpClient. SimpleFIN allows about 24 requests per day and every try (including every
/// retry) is counted against <see cref="SimpleFinOptions.DailyCallBudget"/>, so the policy is built to spend calls rarely and to wait
/// for a slow Bridge instead of giving up and asking again:
/// <list type="bullet">
/// <item><description><see cref="AttemptTimeout"/> 60 s: one <c>GET /accounts</c> aggregates every linked institution and can
/// legitimately take far longer than the library default of 10 s, which abandoned slow but healthy replies and asked again.</description></item>
/// <item><description>No retry after a timeout, a 408, a 429 or a 500: a slow Bridge is not helped by more requests, 429 means the daily
/// limit is already spent (the provider reports it as such) and the next scheduled sync is the right time to try again.</description></item>
/// <item><description>One retry, after the library's short back-off, only for failures that arrive fast and say the request did not get
/// through: a connection-level <see cref="HttpRequestException"/> or a 502 / 503 / 504.</description></item>
/// </list>
/// So a failed fetch makes 1 call (a timeout) or 2 (a fast transport or gateway failure), never the 12 that the stacked default
/// handlers made.
/// </summary>
internal static class SimpleFinResilience
{
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Covers one slow attempt, one fast failure, the retry back-off and a retry that is slow too.</summary>
    internal static readonly TimeSpan TotalRequestTimeout = TimeSpan.FromSeconds(150);

    /// <summary>The library requires at least twice the attempt timeout.</summary>
    internal static readonly TimeSpan CircuitBreakerSamplingDuration = TimeSpan.FromMinutes(5);

    internal static void Apply(HttpStandardResilienceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.AttemptTimeout.Timeout = AttemptTimeout;
        options.TotalRequestTimeout.Timeout = TotalRequestTimeout;
        options.CircuitBreaker.SamplingDuration = CircuitBreakerSamplingDuration;
        options.Retry.MaxRetryAttempts = 1;
        options.Retry.ShouldHandle = static args => ValueTask.FromResult(IsFastFailure(args.Outcome));
    }

    private static bool IsFastFailure(Outcome<HttpResponseMessage> outcome) =>
        outcome.Exception is HttpRequestException
        || outcome.Result is { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout };
}
