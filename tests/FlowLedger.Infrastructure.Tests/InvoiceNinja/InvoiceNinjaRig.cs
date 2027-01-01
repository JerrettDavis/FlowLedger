using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.InvoiceNinja;
using FlowLedger.Infrastructure.Outbound;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Integrations;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using FlowLedger.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.Tests.InvoiceNinja;

/// <summary>
/// The real Invoice Ninja wiring (<see cref="DependencyInjection.AddInvoiceNinja"/> on top of the plugin host gate) with the network replaced by a
/// stub primary handler, a fake host store and resolver, a fake call ledger, a log sink that captures everything down to Trace, and
/// the fixed <see cref="TestClock.Provider"/> as the injected <see cref="TimeProvider"/> (never the wall clock).
/// </summary>
internal sealed class InvoiceNinjaRig : IDisposable
{
    public const string Official = "https://invoicing.co";
    public const string Approved = "https://billing.example.com";

    private readonly ServiceProvider _provider;

    /// <param name="serviceDefaults">Adds the host's default HttpClient resilience (retrying GETs), as <c>FlowLedger.ServiceDefaults</c> does in the API.</param>
    /// <param name="hostLock">The (plugin, host) decision lock; defaults to the no-directory <see cref="NoPluginHostLock"/>.</param>
    /// <param name="encryptionKey">The sealing key (base64), e.g. one shared with a re-key test; a random key by default.</param>
    public InvoiceNinjaRig(bool saas = true, bool enabled = true, bool encryption = true, bool serviceDefaults = false, IPluginHostLock? hostLock = null,
        string? encryptionKey = null)
    {
        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SAAS_MODE"] = saas ? "True" : "False",
            ["InvoiceNinja:Enabled"] = enabled ? "true" : "false",
            ["Secrets:EncryptionKey"] = encryption ? encryptionKey ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null,
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Config);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        services.AddSingleton<IProviderCallLedger>(Ledger);
        services.AddSingleton(Clock);   // registered before AddPluginHosts, whose TryAdd would otherwise fall back to TimeProvider.System
        if (serviceDefaults)
        {
            services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler(o =>
            {
                o.Retry.DisableFor(HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete);
                o.Retry.Delay = TimeSpan.FromMilliseconds(10);
            }));
        }

        DependencyInjection.AddPluginHosts(services, Config);
        DependencyInjection.AddInvoiceNinja(services);
        services.AddSingleton<IHostAddressResolver>(Resolver);
        services.AddScoped<IIntegrationHostStore>(_ => Store);
        if (hostLock is not null)
        {
            services.AddSingleton(hostLock);
        }

        foreach (var local in new[] { false, true })
        {
            services.AddHttpClient(PluginHttpClients.Name(InvoiceNinjaPlugin.Id, local)).ConfigurePrimaryHttpMessageHandler(() => Server);
        }

        _provider = services.BuildServiceProvider();
        Scope = _provider.CreateScope();
    }

    public IConfiguration Config { get; }
    public TimeProvider Clock { get; } = TestClock.Provider;
    public StubServer Server { get; } = new();
    public FakeStore Store { get; } = new();
    public FakeLedger Ledger { get; } = new();
    public CapturingLogs Logs { get; } = new();
    public HostProbeTests.FakeResolver Resolver { get; } = new(IPAddress.Parse("10.0.0.5"));
    public IServiceScope Scope { get; }

    public InvoiceNinjaClient Client => Scope.ServiceProvider.GetRequiredService<InvoiceNinjaClient>();

    /// <summary>A connection for one tenant/login on its own context, built exactly as DI builds it otherwise.</summary>
    /// <param name="login">The verified acting login (<see cref="IPluginActor.LoginId"/>); null falls back to the tenant context's user.</param>
    public InvoiceNinjaConnection Connection(FlowLedgerDbContext db, ITenantContext tenant, bool householdOwner = false, Guid? login = null) =>
        ActivatorUtilities.CreateInstance<InvoiceNinjaConnection>(Scope.ServiceProvider, db, tenant, new Actor(householdOwner, login));

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "InvoiceNinja", name));

    public static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("X-APP-VERSION", "5.14.1");
        return response;
    }

    public void Dispose()
    {
        Scope.Dispose();
        _provider.Dispose();
    }

    private sealed class Actor(bool owner, Guid? login) : IPluginActor
    {
        public ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct) => ValueTask.FromResult(owner);

        public Guid? LoginId => login;
    }

    internal sealed class StubServer : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        /// <summary>Defaults to the authenticated ping fixture.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json(HttpStatusCode.OK, Fixture("ping.json"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            return Task.FromResult(Respond(request));
        }
    }

    internal sealed class FakeStore : IIntegrationHostStore
    {
        public ConcurrentDictionary<string, HostStatus> Decisions { get; } = new(StringComparer.Ordinal);

        /// <summary>Runs at the start of every lookup (a hook to interleave an operator decision or fail a re-check deterministically).</summary>
        public Func<Task>? BeforeFind { get; set; }

        public async Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct)
        {
            if (BeforeFind is { } hook)
            {
                await hook();
            }

            return Decisions.TryGetValue(host, out var s) ? new HostDecision(pluginId, host, s, null, null) : null;
        }

        public Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct) => throw new NotSupportedException();
    }

    internal sealed class FakeLedger : IProviderCallLedger
    {
        public ConcurrentQueue<ProviderCallRecord> Calls { get; } = new();

        public Task RecordAsync(ProviderCallRecord call, CancellationToken ct = default)
        {
            Calls.Enqueue(call);
            return Task.CompletedTask;
        }

        public Task<long> CountSinceAsync(string provider, DateTimeOffset sinceUtc, CancellationToken ct = default) => Task.FromResult(0L);
    }

    internal sealed class CapturingLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLogs sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                sink.Lines.Enqueue($"{category} scope: {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var structured = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
                sink.Lines.Enqueue($"{category} {logLevel}: {formatter(state, exception)} {structured} {exception}");
            }
        }
    }
}
