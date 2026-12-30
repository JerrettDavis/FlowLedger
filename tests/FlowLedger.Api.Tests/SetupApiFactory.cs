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

    internal FakeLiveProbes Live { get; } = new();

    internal CapturingLogs Logs { get; } = new();

    internal FakeEscrow Escrow { get; } = new();

    internal FakeDuplicates Duplicates { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("SAAS_MODE", "true");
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
            services.RemoveAll<ISimpleFinProbe>();
            services.RemoveAll<IMxProbe>();
            services.RemoveAll<IQuilttProbe>();
            services.RemoveAll<IOidcDiscoveryProbe>();
            services.AddSingleton<ISimpleFinProbe>(Live);
            services.AddSingleton<IMxProbe>(Live);
            services.AddSingleton<IQuilttProbe>(Live);
            services.AddSingleton<IOidcDiscoveryProbe>(Live);
            services.RemoveAll<IEscrowRehearsal>();
            services.RemoveAll<IDuplicateTenantRehearsal>();
            services.AddSingleton<IEscrowRehearsal>(Escrow);
            services.AddSingleton<IDuplicateTenantRehearsal>(Duplicates);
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
        Live.Reset();
        Escrow.Reset();
        Duplicates.Reset();
        Logs.Clear();
    }

    /// <summary>Stands in for the key lifecycle: proves a pasted KEK equal to <see cref="ValidKek"/>. Nothing here touches key material beyond that comparison.</summary>
    internal sealed class FakeEscrow : IEscrowRehearsal
    {
        public const string ValidKek = "ESCROW-KEK-FAKE-not-a-real-key-0001";

        public bool Available { get; set; } = true;

        public string? CurrentKekId => "aabbccdd";

        public string? DirectoryKeyId => null;

        public void Reset() => Available = true;

        public Task<EscrowProof> ProveAsync(string pastedKek, CancellationToken ct) => Task.FromResult(pastedKek == ValidKek
            ? new EscrowProof("proven", "KEK: proven.", "aabbccdd", "aabbccdd", 2, 2, 0, 0)
            : new EscrowProof("not-proven", "KEK: the escrow copy is not the key this host runs with.", "11223344", "aabbccdd", 2, 0, 0, 0));
    }

    /// <summary>An in-memory mirror pair; the removal records what it was asked to erase.</summary>
    internal sealed class FakeDuplicates : IDuplicateTenantRehearsal
    {
        public static readonly Guid Household = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid Mirror = Guid.Parse("22222222-2222-2222-2222-222222222222");

        private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public List<Guid> Removed { get; } = [];

        public BackupFacts? Backup { get; set; }

        public void Reset()
        {
            Removed.Clear();
            Backup = null;
        }

        public Task<DuplicateDetection> DetectAsync(CancellationToken ct) => Task.FromResult(new DuplicateDetection(
            [
                new DuplicateTenantInfo(Household, "active", Now.AddDays(-90), 1, ["owner@example.test"], Now, 3, 800, true),
                new DuplicateTenantInfo(Mirror, "active", Now.AddDays(-30), 1, ["twin@example.test"], null, 3, 735, false),
            ],
            [new DuplicatePairInfo(Household, Mirror, 800, 735, 735, 1.0)],
            Mirror,
            "mirrors"));

        public Task<BackupFacts?> LatestBackupAsync(CancellationToken ct) => Task.FromResult(Backup);

        public Task<BackupFacts> SnapshotAsync(CancellationToken ct) => Task.FromResult(Backup = new BackupFacts(Now, true, true, null));

        public string ConfirmationTokenFor(Guid tenantId) => "remove-" + tenantId.ToString("N")[..12];

        public Task<DuplicateRemoval> RemoveAsync(Guid tenantId, string confirmation, CancellationToken ct)
        {
            if (Backup is null)
            {
                throw new RehearsalRefusedException("No verified backup finished within the last 60 minutes.");
            }

            Removed.Add(tenantId);
            return Task.FromResult(new DuplicateRemoval(true, 735, 0, 0));
        }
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

    /// <summary>The live-check probes (#338, #308): each records its calls and can be told to fail. None of them can reach a provider.</summary>
    internal sealed class FakeLiveProbes : ISimpleFinProbe, IMxProbe, IQuilttProbe, IOidcDiscoveryProbe
    {
        public int SimpleFinCalls { get; private set; }

        public int MxCalls { get; private set; }

        public int QuilttCalls { get; private set; }

        public List<string> DiscoveryUrls { get; } = [];

        public string? FailMx { get; set; }

        public void Reset()
        {
            SimpleFinCalls = MxCalls = QuilttCalls = 0;
            DiscoveryUrls.Clear();
            FailMx = null;
        }

        public Task ProbeAsync(string accessUrl, CancellationToken ct)
        {
            SimpleFinCalls++;
            return Task.CompletedTask;
        }

        public Task ProbeAsync(string environment, string clientId, string apiKey, CancellationToken ct)
        {
            MxCalls++;
            return FailMx is null ? Task.CompletedTask : throw new SetupProbeException(FailMx);
        }

        public Task ProbeAsync(CancellationToken ct)
        {
            QuilttCalls++;
            return Task.CompletedTask;
        }

        public Task<OidcMetadata> FetchAsync(string discoveryUrl, CancellationToken ct)
        {
            DiscoveryUrls.Add(discoveryUrl);
            return Task.FromResult(new OidcMetadata("https://accounts.google.com", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token"));
        }
    }

    /// <summary>The real host facts, except that the tenant signing key reads as configured.</summary>
    internal sealed class OverlayHost(ISetupHost inner) : ISetupHost
    {
        public DateTimeOffset StartedUtc => inner.StartedUtc;

        public bool Enabled => inner.Enabled;

        public bool IsDevelopment => inner.IsDevelopment;

        // A developer machine may carry real provider credentials in user secrets or the environment; those would lock the wizard's provider fields ("set by the
        // environment") and make the live-check tests depend on the machine, so the provider sections read as unset here.
        public string? EnvironmentValue(string configKey) =>
            configKey.StartsWith("Mx:", StringComparison.Ordinal) || configKey.StartsWith("SimpleFin:", StringComparison.Ordinal)
            || configKey.StartsWith("Quiltt:", StringComparison.Ordinal) || configKey.StartsWith("Auth:External:", StringComparison.Ordinal)
                ? null
                : inner.EnvironmentValue(configKey);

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
