using FlowLedger.Application.Features.Setup;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Api.Tests;

/// <summary>
/// Host for the operator setup wizard tests (#297). Every probe (Stripe, SMTP, Turnstile, database role) is replaced by a fake, so a verify call cannot
/// reach the network, and every log line is captured so a test can prove a secret never appears in one. The keys the keys step looks for are supplied
/// by configuration, as an operator would supply them in the environment.
/// </summary>
public sealed class SetupApiFactory : FlowLedgerApiFactory
{
    internal FakeStripe Stripe { get; } = new();

    internal FakeSmtp Smtp { get; } = new();

    internal FakeTurnstile Turnstile { get; } = new();

    internal CapturingLogs Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Secrets:EncryptionKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 3)).ToArray()));
        // The wizard tests model a host without the ADR 0023 directory store and its key ("deliberately off"): the suite-wide flags-on switches (#317) put the
        // directory, its key and the column groups into the process environment, so this host overrides them last. Column encryption has no bearing on the wizard.
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TenantProtection:Directory"] = "false",
            ["TenantProtection:DirectoryKey"] = null,
            ["TenantProtection:ColumnEncryption"] = "false",
            ["TenantProtection:BlindFingerprint"] = "false",
            ["TenantProtection:TransactionTextEncryption"] = "false",
        }));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IStripeReadClient>();
            services.RemoveAll<ISmtpProbe>();
            services.RemoveAll<ITurnstileProbe>();
            services.RemoveAll<IDatabaseProbe>();
            // Api:TenantSigningKey would make every request need a signed tenant assertion, so the keys step is shown the key through an overlay instead.
            var hostType = services.Single(d => d.ServiceType == typeof(ISetupHost)).ImplementationType!;
            services.RemoveAll<ISetupHost>();
            services.AddSingleton<ISetupHost>(sp => new OverlayHost((ISetupHost)ActivatorUtilities.CreateInstance(sp, hostType)));
            services.AddSingleton<IStripeReadClient>(Stripe);
            services.AddSingleton<ISmtpProbe>(Smtp);
            services.AddSingleton<ITurnstileProbe>(Turnstile);
            services.AddSingleton<IDatabaseProbe, FakeDatabase>();
            services.AddLogging(b => b.AddProvider(Logs));
        });
    }

    internal void ResetFakes()
    {
        Stripe.Reset();
        Smtp.Reset();
        Turnstile.Reset();
        Logs.Clear();
    }

    internal sealed class FakeStripe : IStripeReadClient
    {
        public int Calls { get; private set; }

        public string? FailWith { get; set; }

        public bool PricesAreLive { get; set; }

        public void Reset()
        {
            Calls = 0;
            FailWith = null;
            PricesAreLive = false;
        }

        public Task<string> GetAccountIdAsync(string secretKey, CancellationToken ct)
        {
            Calls++;
            return FailWith is null ? Task.FromResult("acct_fake") : throw new SetupProbeException(FailWith);
        }

        public Task<StripePriceInfo?> GetPriceAsync(string secretKey, string priceId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<StripePriceInfo?>(new StripePriceInfo(priceId, true, PricesAreLive, true));
        }
    }

    internal sealed class FakeSmtp : ISmtpProbe
    {
        public List<string> Hosts { get; } = [];

        public string? FailWith { get; set; }

        public void Reset()
        {
            Hosts.Clear();
            FailWith = null;
        }

        public Task ProbeAsync(SmtpProbeRequest request, CancellationToken ct)
        {
            Hosts.Add(request.Host);
            return FailWith is null ? Task.CompletedTask : throw new SetupProbeException(FailWith);
        }
    }

    internal sealed class FakeTurnstile : ITurnstileProbe
    {
        public bool Accepts { get; set; } = true;

        public void Reset() => Accepts = true;

        public Task<bool> SecretAcceptedAsync(string secret, CancellationToken ct) => Task.FromResult(Accepts);
    }

    /// <summary>The real host facts, except that the tenant signing key reads as configured.</summary>
    internal sealed class OverlayHost(ISetupHost inner) : ISetupHost
    {
        public DateTimeOffset StartedUtc => inner.StartedUtc;

        public bool Enabled => inner.Enabled;

        public bool IsDevelopment => inner.IsDevelopment;

        public string? EnvironmentValue(string configKey) => inner.EnvironmentValue(configKey);

        public string? ConfigValue(string configKey) => configKey == "Api:TenantSigningKey" ? new string('a', 64) : inner.ConfigValue(configKey);
    }

    internal sealed class FakeDatabase : IDatabaseProbe
    {
        public Task<DatabaseRoleInfo> InspectAsync(CancellationToken ct) => Task.FromResult(new DatabaseRoleInfo("flowledger_app", false, false));
    }

    /// <summary>Collects every formatted log message (and exception text) so a test can assert a secret never reached a log.</summary>
    internal sealed class CapturingLogs : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => [.. _lines];

        public void Clear() => _lines.Clear();

        public ILogger CreateLogger(string categoryName) => new Capture(_lines);

        public void Dispose()
        {
        }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " " + exception));
        }
    }
}
