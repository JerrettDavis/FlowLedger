using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.Integrations.SimpleFin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Integrations.Tests.SimpleFin;

/// <summary>
/// The SimpleFIN Bridge sometimes answers a valid request with a 307 and a same-host Location before a 200, which used to fail the
/// whole sync as "SimpleFIN returned HTTP 307.". The client still never auto-redirects (so credentials cannot follow a redirect to
/// another host); <see cref="SameOriginRedirectHandler"/> follows a few 307/308 hops to the same scheme, host and port only.
/// All hosts, names and secrets below are made up.
/// </summary>
public sealed class SimpleFinRedirectTests
{
    private const string Secret = "s3cr3t-not-real";
    private static readonly Uri Origin = new("https://bridge.example/simplefin/");

    private const string AccountsJson = """
    { "errors": [], "accounts": [
        { "org": { "id": "example", "name": "Example Bank" }, "id": "chk1", "name": "Everyday Checking",
          "currency": "USD", "balance": "10.00", "transactions": [] } ] }
    """;

    /// <summary>Plays a script of responses and records every request that actually reaches the "network".</summary>
    private sealed class ScriptedPrimary(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] script) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Authorization)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            var step = script[Math.Min(Seen.Count, script.Length) - 1];
            return step(request, ct);
        }
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Redirect(HttpStatusCode status, string? location) =>
        (_, _) =>
        {
            var r = new HttpResponseMessage(status);
            if (location is not null)
            {
                r.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            }

            return Task.FromResult(r);
        };

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Ok(string body = AccountsJson) =>
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }

    private static HttpClient Client(
        ScriptedPrimary primary, ILogger? logger = null, TimeSpan? timeLimit = null, int maxRedirects = SameOriginRedirectHandler.MaxRedirects)
    {
        var handler = new SameOriginRedirectHandler(logger ?? NullLogger.Instance, maxRedirects: maxRedirects, timeLimit: timeLimit, hopDelay: TimeSpan.Zero)
        {
            InnerHandler = primary,
        };
        var http = new HttpClient(handler) { BaseAddress = Origin };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("user:" + Secret)));
        return http;
    }

    [Fact]
    public async Task Relative_locations_resolve_against_the_previous_hop()
    {
        var primary = new ScriptedPrimary(
            Redirect(HttpStatusCode.TemporaryRedirect, "/jobs/42?pending=1"),
            Redirect(HttpStatusCode.PermanentRedirect, "?pending=0"),
            Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.Seen[2].Uri.Should().Be(new Uri("https://bridge.example/jobs/42?pending=0"));
    }

    [Fact]
    public async Task A_relative_same_host_307_is_followed_to_the_200_with_the_credentials()
    {
        var primary = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts?start-date=1&pending=1"), Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts?start-date=1&pending=1");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.Seen.Should().HaveCount(2);
        primary.Seen[1].Uri.Should().Be(new Uri("https://bridge.example/simplefin/accounts?start-date=1&pending=1"));
        primary.Seen.Should().OnlyContain(s => s.Method == HttpMethod.Get && s.Authorization != null && s.Authorization.StartsWith("Basic ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_307s_in_a_row_are_followed_to_the_200()
    {
        var primary = new ScriptedPrimary(
            Redirect(HttpStatusCode.TemporaryRedirect, "accounts?start-date=1&pending=1"),
            Redirect(HttpStatusCode.TemporaryRedirect, "https://bridge.example/simplefin/accounts?start-date=1&pending=1"),
            Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts?start-date=1&pending=1");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.Seen.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_308_is_followed_too()
    {
        var primary = new ScriptedPrimary(Redirect(HttpStatusCode.PermanentRedirect, "/simplefin/accounts"), Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        primary.Seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task Too_many_redirects_gives_up_and_returns_the_last_307_after_a_bounded_number_of_requests()
    {
        var primary = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts"));
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        primary.Seen.Should().HaveCount(1 + SameOriginRedirectHandler.MaxRedirects, "the first request plus the allowed hops, never more");
    }

    [Theory]
    [InlineData("https://other.example/simplefin/accounts", "a different host")]
    [InlineData("http://bridge.example/simplefin/accounts", "a different scheme (downgrade)")]
    [InlineData("https://bridge.example:8443/simplefin/accounts", "a different port")]
    [InlineData("//other.example/simplefin/accounts", "a scheme-relative URL to another host")]
    [InlineData("https://user:pw@bridge.example/simplefin/accounts", "a target that carries user-info")]
    [InlineData(null, "no Location at all")]
    public async Task A_redirect_to_anywhere_but_the_same_origin_is_refused_and_no_second_request_is_sent(string? location, string why)
    {
        var primary = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, location), Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect, why);
        primary.Seen.Should().ContainSingle(why + ": nothing, and so no credentials, may be sent anywhere else")
            .Which.Uri.Host.Should().Be("bridge.example");
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    public async Task Other_redirect_statuses_are_not_followed_even_to_the_same_host(HttpStatusCode status)
    {
        var primary = new ScriptedPrimary(Redirect(status, "/simplefin/accounts"), Ok());
        using var http = Client(primary);

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(status);
        primary.Seen.Should().ContainSingle();
    }

    [Fact]
    public async Task A_request_with_a_body_is_never_replayed()
    {
        var primary = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts"), Ok());
        using var http = Client(primary);

        using var resp = await http.PostAsync("accounts", new StringContent("{}"));

        resp.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        primary.Seen.Should().ContainSingle();
    }

    [Fact]
    public async Task Cancelling_while_a_hop_is_in_flight_cancels_the_call()
    {
        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new ScriptedPrimary(
            Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts"),
            async (_, ct) =>
            {
                secondRequestStarted.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        using var http = Client(primary);
        using var cts = new CancellationTokenSource();

        var call = http.GetAsync("accounts", cts.Token);
        await secondRequestStarted.Task;
        await cts.CancelAsync();

        Func<Task> awaitCall = () => call;
        await awaitCall.Should().ThrowAsync<OperationCanceledException>();
        primary.Seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_hop_that_outlasts_the_time_limit_gives_up_with_the_last_307_instead_of_hanging()
    {
        var primary = new ScriptedPrimary(
            Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts"),
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        using var http = Client(primary, timeLimit: TimeSpan.FromMilliseconds(100));

        using var resp = await http.GetAsync("accounts");

        resp.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        primary.Seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task Logs_never_contain_the_host_the_credentials_or_the_redirect_target()
    {
        var logger = new CapturingLogger();
        var followed = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts?token=hop-token"), Ok());
        var refused = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "https://other.example/simplefin/accounts?token=hop-token"));
        var endless = new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts?token=hop-token"));

        foreach (var primary in new[] { followed, refused, endless })
        {
            using var http = Client(primary, logger);
            using var resp = await http.GetAsync("accounts");
        }

        logger.Messages.Should().NotBeEmpty();
        logger.Messages.Should().NotContain(m =>
            m.Contains("bridge.example", StringComparison.OrdinalIgnoreCase)
            || m.Contains("other.example", StringComparison.OrdinalIgnoreCase)
            || m.Contains(Secret, StringComparison.Ordinal)
            || m.Contains("hop-token", StringComparison.Ordinal)
            || m.Contains("Basic", StringComparison.Ordinal));
    }

    // ── Through the real pipeline: AddSimpleFinProvider (resilience → redirect handler → call guard → network) ──

    private sealed class CountingLedger : IProviderCallLedger
    {
        public List<ProviderCallRecord> Calls { get; } = [];

        public Task RecordAsync(ProviderCallRecord call, CancellationToken ct = default)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }

        public Task<long> CountSinceAsync(string provider, DateTimeOffset sinceUtc, CancellationToken ct = default) => Task.FromResult((long)Calls.Count);
    }

    private static (SimpleFinFinancialDataProvider Provider, ScriptedPrimary Primary, CountingLedger Ledger) Pipeline(
        ScriptedPrimary primary, int dailyBudget = 24)
    {
        var settings = new Dictionary<string, string?>
        {
            ["SimpleFin:Enabled"] = "true",
            ["SimpleFin:AccessUrl"] = "https://user:" + Secret + "@bridge.example/simplefin",
            ["SimpleFin:DailyCallBudget"] = dailyBudget.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var ledger = new CountingLedger();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProviderCallLedger>(ledger);
        services.AddSimpleFinProvider(configuration);
        services.AddHttpClient(nameof(SimpleFinFinancialDataProvider)).ConfigurePrimaryHttpMessageHandler(() => primary);
        return (services.BuildServiceProvider().GetRequiredService<SimpleFinFinancialDataProvider>(), primary, ledger);
    }

    [Fact]
    public async Task The_provider_recovers_from_a_same_host_307_and_every_hop_is_a_counted_call()
    {
        var (provider, primary, ledger) = Pipeline(new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts?start-date=1"), Ok()));

        var accounts = await provider.GetAccountsAsync(SimpleFinFinancialDataProvider.MemberId);

        accounts.Should().ContainSingle().Which.Name.Should().Contain("Everyday Checking");
        primary.Seen.Should().HaveCount(2);
        ledger.Calls.Should().HaveCount(2, "each followed request goes through the call guard: it is recorded and counts toward the budgets");
        ledger.Calls.Select(c => c.StatusCode).Should().Equal(307, 200);
        primary.Seen.Should().OnlyContain(s => s.Authorization != null && s.Authorization.StartsWith("Basic ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_followed_hop_is_still_stopped_by_the_daily_budget()
    {
        var (provider, primary, ledger) = Pipeline(new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "/simplefin/accounts?start-date=1"), Ok()), dailyBudget: 1);

        var act = () => provider.GetAccountsAsync(SimpleFinFinancialDataProvider.MemberId);

        await act.Should().ThrowAsync<ProviderCallBudgetExceededException>().WithMessage("*Daily*");
        primary.Seen.Should().ContainSingle("the budget of 1 was spent by the first request, so the hop was never sent");
        ledger.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_cross_host_307_still_fails_the_sync_with_the_same_message_and_leaks_nothing()
    {
        var (provider, primary, _) = Pipeline(new ScriptedPrimary(Redirect(HttpStatusCode.TemporaryRedirect, "https://other.example/simplefin/accounts?token=hop-token"), Ok()));

        var act = () => provider.GetAccountsAsync(SimpleFinFinancialDataProvider.MemberId);

        var ex = (await act.Should().ThrowAsync<TransientProviderException>()).Which;
        ex.Message.Should().Be("SimpleFIN returned HTTP 307.");
        primary.Seen.Should().ContainSingle().Which.Uri.Host.Should().Be("bridge.example");
    }
}
