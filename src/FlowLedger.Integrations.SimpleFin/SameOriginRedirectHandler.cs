using System.Net;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Integrations.SimpleFin;

/// <summary>
/// Follows a few HTTP 307 / 308 replies from the SimpleFIN Bridge, but only to the same scheme, host and port as the original
/// request (which is built from the configured access URL). The Bridge sometimes answers a valid request with a 307 and a same-host
/// <c>Location</c> ("response not ready yet") before a 200, and the client is built with <c>AllowAutoRedirect = false</c> so that
/// the Basic credentials can never travel to another host; without this handler such a reply failed the whole sync.
/// <para>
/// Safety rules: only 307/308 (any other redirect keeps failing as before); only GET/HEAD without a body; the follow-up request is
/// built here (never by the framework), so credentials are copied only after the target is proven to be the same origin and never
/// when it carries user-info; at most <see cref="MaxRedirects"/> hops within <see cref="TimeLimit"/>. When a redirect is refused or
/// the limits run out, the last redirect response is returned unchanged, so the provider reports it exactly as before
/// ("SimpleFIN returned HTTP 307."). Logs and messages carry only counts and status codes, never the URL, host, credentials or
/// <c>Location</c>.
/// </para>
/// <para>
/// Placed directly outside the call guard in the pipeline, so every followed request is its own counted, budget-checked and
/// ledgered call (kill switch and daily / monthly budgets apply to each hop).
/// </para>
/// </summary>
internal sealed partial class SameOriginRedirectHandler : DelegatingHandler
{
    /// <summary>Most redirects followed per request (so at most four calls reach the Bridge for one logical request).</summary>
    internal const int MaxRedirects = 3;

    /// <summary>
    /// Overall limit for all hops after the first response. A followed request is the real data request, so it gets the same fair wait
    /// as a plain one (see <see cref="SimpleFinResilience"/>): this stays inside the 60 s attempt timeout with room for the first reply.
    /// </summary>
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(45);

    /// <summary>Pause before each hop, so a "not ready yet" answer has a moment to become ready instead of being asked again at once.</summary>
    internal static readonly TimeSpan HopDelay = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly int _maxRedirects;
    private readonly TimeSpan _timeLimit;
    private readonly TimeSpan _hopDelay;

    public SameOriginRedirectHandler(
        ILogger logger,
        TimeProvider? time = null,
        int maxRedirects = MaxRedirects,
        TimeSpan? timeLimit = null,
        TimeSpan? hopDelay = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _maxRedirects = maxRedirects;
        _timeLimit = timeLimit ?? TimeLimit;
        _hopDelay = hopDelay ?? HopDelay;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var current = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!IsFollowableRedirect(current) || !CanReplay(request))
        {
            return current;
        }

        var origin = request.RequestUri!;
        var currentUri = origin;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeLimit);
        try
        {
            for (var followed = 0; IsFollowableRedirect(current); followed++)
            {
                if (followed >= _maxRedirects)
                {
                    LogRedirectLimit(_maxRedirects);
                    return current;
                }

                var target = SameOriginTarget(origin, currentUri, current);
                if (target is null)
                {
                    LogRedirectRefused((int)current.StatusCode);
                    return current;
                }

                LogFollowing((int)current.StatusCode, followed + 1, _maxRedirects);
                HttpResponseMessage next;
                try
                {
                    if (_hopDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_hopDelay, _time, deadline.Token).ConfigureAwait(false);
                    }

                    next = await base.SendAsync(CopyTo(request, target), deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    LogTimeLimit();
                    return current;
                }

                current.Dispose();
                current = next;
                currentUri = target;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static bool IsFollowableRedirect(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    // 307/308 keep the method and body; only bodyless safe requests are replayed (the provider only issues GETs).
    private static bool CanReplay(HttpRequestMessage request) =>
        request.RequestUri is { IsAbsoluteUri: true }
        && request.Content is null
        && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);

    /// <summary>The resolved <c>Location</c> when it has the same scheme, host and port as <paramref name="origin"/> and no user-info, else null.</summary>
    private static Uri? SameOriginTarget(Uri origin, Uri currentUri, HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        if (location is null)
        {
            return null;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        var sameOrigin = string.Equals(target.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(target.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
                         && target.Port == origin.Port
                         && string.IsNullOrEmpty(target.UserInfo);
        return sameOrigin ? target : null;
    }

    private static HttpRequestMessage CopyTo(HttpRequestMessage request, Uri target)
    {
        var copy = new HttpRequestMessage(request.Method, target) { Version = request.Version, VersionPolicy = request.VersionPolicy };
        foreach (var header in request.Headers)
        {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return copy;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SimpleFIN answered HTTP {Status}; following same-host redirect {Hop} of {Max}.")]
    private partial void LogFollowing(int status, int hop, int max);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SimpleFIN answered HTTP {Status} with a redirect to somewhere other than the access URL's scheme, host and port (or without a usable target); not followed.")]
    private partial void LogRedirectRefused(int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SimpleFIN kept redirecting after {Max} redirects; giving up.")]
    private partial void LogRedirectLimit(int max);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SimpleFIN redirects did not settle within the time limit; giving up.")]
    private partial void LogTimeLimit();
}
