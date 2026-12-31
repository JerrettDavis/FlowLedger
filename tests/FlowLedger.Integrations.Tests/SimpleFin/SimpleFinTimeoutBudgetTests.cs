using System.Net;
using System.Text;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.Integrations.SimpleFin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Polly.Timeout;

namespace FlowLedger.Integrations.Tests.SimpleFin;

/// <summary>
/// How many provider calls one SimpleFIN fetch makes, and how long it is willing to wait. SimpleFIN allows about 24 requests a day and
/// every try is counted against <see cref="SimpleFinOptions.DailyCallBudget"/>, so a failed sync must not spend the day's allowance, and
/// a slow but healthy reply must not be abandoned and asked for again.
/// <para>
/// The hosts (Api, Worker, Web) call <c>AddServiceDefaults</c>, which adds a standard resilience handler to every HttpClient. These tests
/// build the same host composition, put a fake server behind the real SimpleFIN registration and drive a fake clock, so a 60 second
/// timeout takes no real time. Before the fix a server that never answered cost 12 calls per fetch (two stacked retry layers) and a
/// healthy reply that took 25 s was never accepted. Hosts, secrets and data are made up.
/// </para>
/// </summary>
public sealed class SimpleFinTimeoutBudgetTests
{
    private const string AccountsJson = """
    { "errors": [], "accounts": [
        { "org": { "id": "example", "name": "Example Bank" }, "id": "chk1", "name": "Everyday Checking",
          "currency": "USD", "balance": "10.00", "transactions": [] } ] }
    """;

    private sealed class CountingLedger : IProviderCallLedger
    {
        public List<ProviderCallRecord> Calls { get; } = [];

        public Task RecordAsync(ProviderCallRecord call, CancellationToken ct = default)
        {
            lock (Calls)
            {
                Calls.Add(call);
            }

            return Task.CompletedTask;
        }

        public Task<long> CountSinceAsync(string provider, DateTimeOffset sinceUtc, CancellationToken ct = default) => Task.FromResult((long)Calls.Count);
    }

    private delegate Task<HttpResponseMessage> Step(HttpRequestMessage request, CancellationToken ct);

    /// <summary>The fake server: plays one step per request (the last step repeats) and counts what reaches it.</summary>
    private sealed class FakeServer(FakeTimeProvider time, params Step[] steps) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var index = Interlocked.Increment(ref _requests) - 1;
            return steps[Math.Min(index, steps.Length - 1)](request, ct);
        }

        public FakeTimeProvider Time => time;
    }

    private static Step Never(FakeTimeProvider time) => async (_, ct) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, time, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    };

    private static Step OkAfter(FakeTimeProvider time, TimeSpan delay) => async (_, ct) =>
    {
        await Task.Delay(delay, time, ct);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AccountsJson, Encoding.UTF8, "application/json") };
    };

    private static Step Status(HttpStatusCode status) => (_, _) => Task.FromResult(new HttpResponseMessage(status));

    private static Step Redirect(string location) => (_, _) =>
    {
        var r = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        r.Headers.Location = new Uri(location, UriKind.Relative);
        return Task.FromResult(r);
    };

    private static Step ConnectionFails() => (_, _) => throw new HttpRequestException("connection refused (fake)");

    private static (IHost Host, CountingLedger Ledger, FakeTimeProvider Time) Compose(Func<FakeTimeProvider, HttpMessageHandler> server, Action<IServiceCollection>? more = null)
    {
        var time = new FakeTimeProvider(FlowLedger.TestSupport.TestClock.Instant);
        var ledger = new CountingLedger();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SimpleFin:Enabled"] = "true",
            ["SimpleFin:AccessUrl"] = "https://user:not-a-real-secret@bridge.example/simplefin",
        });
        builder.AddServiceDefaults(); // the real host-wide HttpClient defaults, exactly as Api, Worker and Web get them
        builder.Services.AddSingleton<IProviderCallLedger>(ledger);
        builder.Services.AddSimpleFinProvider(builder.Configuration);
        var handler = server(time);
        builder.Services.AddHttpClient(nameof(SimpleFinFinancialDataProvider)).ConfigurePrimaryHttpMessageHandler(() => handler);
        more?.Invoke(builder.Services);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        return (builder.Build(), ledger, time);
    }

    private static async Task<(TimeSpan Elapsed, Exception? Error)> RunAsync(Task call, FakeTimeProvider time)
    {
        var elapsed = TimeSpan.Zero;
        while (!call.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            elapsed += TimeSpan.FromSeconds(1);
            await Task.Delay(2);
            if (elapsed > TimeSpan.FromHours(1))
            {
                throw new TimeoutException("The call never finished within an hour of fake time.");
            }
        }

        try
        {
            await call;
            return (elapsed, null);
        }
        catch (Exception ex)
        {
            return (elapsed, ex);
        }
    }

    private static Task<(TimeSpan Elapsed, Exception? Error)> FetchAsync(IHost host, FakeTimeProvider time) =>
        RunAsync(host.Services.GetRequiredService<SimpleFinFinancialDataProvider>().GetAccountsAsync(SimpleFinFinancialDataProvider.MemberId), time);

    [Fact]
    public async Task A_bridge_that_never_answers_costs_one_call_and_one_minute_not_twelve_calls()
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, Never(t)));

        var (elapsed, error) = await FetchAsync(host, time);

        server!.Requests.Should().Be(1, "a timeout is never retried: the next scheduled sync is the time to ask again");
        ledger.Calls.Should().ContainSingle("and so only one call is spent from the day's 24");
        error.Should().BeOfType<TimeoutRejectedException>();
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(60), "it waits the full 60 s attempt timeout").And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(62));
    }

    [Fact]
    public async Task A_slow_but_healthy_reply_is_accepted_instead_of_abandoned_at_ten_seconds()
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, OkAfter(t, TimeSpan.FromSeconds(25))));

        var (elapsed, error) = await FetchAsync(host, time);

        error.Should().BeNull();
        server!.Requests.Should().Be(1);
        ledger.Calls.Should().ContainSingle();
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(25)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(27));
    }

    [Fact]
    public async Task A_slow_reply_after_a_same_host_redirect_is_accepted_too()
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, Redirect("/simplefin/accounts?start-date=1"), OkAfter(t, TimeSpan.FromSeconds(25))));

        var (_, error) = await FetchAsync(host, time);

        error.Should().BeNull("the followed request is the real data request and gets the same fair wait");
        server!.Requests.Should().Be(2);
        ledger.Calls.Should().HaveCount(2, "each hop is still a counted call");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task A_fast_gateway_failure_is_retried_once_and_then_succeeds(HttpStatusCode status)
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, Status(status), OkAfter(t, TimeSpan.Zero)));

        var (_, error) = await FetchAsync(host, time);

        error.Should().BeNull();
        server!.Requests.Should().Be(2);
        ledger.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_fast_gateway_failure_that_keeps_happening_stops_after_one_retry()
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, Status(HttpStatusCode.ServiceUnavailable)));

        var (_, error) = await FetchAsync(host, time);

        error.Should().BeOfType<TransientProviderException>().Which.Message.Should().Be("SimpleFIN returned HTTP 503.");
        server!.Requests.Should().Be(2, "one try and one retry, never more");
        ledger.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_connection_failure_is_retried_once()
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, ConnectionFails()));

        var (_, error) = await FetchAsync(host, time);

        error.Should().BeOfType<HttpRequestException>();
        server!.Requests.Should().Be(2);
        ledger.Calls.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Rate_limit_and_ambiguous_failures_are_never_retried(HttpStatusCode status)
    {
        FakeServer? server = null;
        var (host, ledger, time) = Compose(t => server = new FakeServer(t, Status(status), OkAfter(t, TimeSpan.Zero)));

        var (_, error) = await FetchAsync(host, time);

        error.Should().BeAssignableTo<ProviderException>();
        server!.Requests.Should().Be(1, "429 means the daily limit is spent; 408 and 500 do not say the request was not processed");
        ledger.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_connector_on_the_shared_default_policy_has_one_retry_layer_not_two()
    {
        // Any connector registered with AddConnectorHttpClient and no tuning (Mx, Quiltt use this): 10 s per try, up to 3 retries,
        // 30 s in total. Under the host defaults that used to be wrapped in a second layer (up to 12 calls); now it is this one.
        FakeServer? server = null;
        var ledger = new CountingLedger();
        var time = new FakeTimeProvider(FlowLedger.TestSupport.TestClock.Instant);
        var builder = Host.CreateApplicationBuilder();
        builder.AddServiceDefaults();
        builder.Services.AddSingleton<IProviderCallLedger>(ledger);
        builder.Services.AddConnectorHttpClient<DefaultPolicyClient>((_, http) => http.BaseAddress = new Uri("https://provider.example/"))
            .ConfigurePrimaryHttpMessageHandler(() => server = new FakeServer(time, Never(time)))
            .AddConnectorCallGuard("test-provider", "Test:CallsPaused", _ => new ConnectorCallPolicy(false, 0, 0));
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        using var host = builder.Build();

        var (_, error) = await RunAsync(host.Services.GetRequiredService<DefaultPolicyClient>().Http.GetAsync("things"), time);

        error.Should().BeOfType<TimeoutRejectedException>();
        server!.Requests.Should().Be(3, "three 10 s tries fit the 30 s total timeout; before the fix a second layer repeated that 4 times (12)");
        ledger.Calls.Should().HaveCount(3);
    }

    public sealed class DefaultPolicyClient(HttpClient http)
    {
        public HttpClient Http { get; } = http;
    }
}
