using FlowLedger.Application.Abstractions;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Respawn;
using Testcontainers.PostgreSql;

namespace FlowLedger.Api.Tests;

/// <summary>
/// Custom WebApplicationFactory for FlowLedger API integration tests.
/// Starts a PostgreSQL Testcontainer, supplies the connection string + a test API key
/// via in-memory configuration, applies migrations (via a standalone tenant-free context
/// so it works in both Development and Production), and provides Respawn-based reset.
///
/// Defaults to the Development environment so DevTenantContext is used.
/// <see cref="FailClosedApiFactory"/> overrides the environment to Production to test
/// fail-closed tenant resolution.
/// </summary>
public class FlowLedgerApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _objectStoragePath = Path.Combine(Path.GetTempPath(), $"flowledger-api-{Guid.NewGuid():N}");

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("flowledger_api_test")
        .WithUsername("test")
        .WithPassword("test_password_local")
        .Build();

    private Respawner _respawner = null!;

    /// <summary>The API key used for authenticated test requests. Non-default so the
    /// Production startup guard is satisfied in <see cref="FailClosedApiFactory"/>.</summary>
    public const string DevApiKey = "integration-test-key-not-for-production";

    /// <summary>Explicit Simulated webhook secret; the provider has no default (#133).</summary>
    public const string WebhookSecret = "api-test-webhook-secret";

    /// <summary>The demo tenant ID used when tests need a valid tenant header.</summary>
    // Static ctor: env vars outrank user-secrets and are read when the host builder is created
    // (unlike ConfigureAppConfiguration, which Program's eager config reads can miss). Without
    // this, a developer's Api user-secrets (Mx:Enabled=true + real creds) leak into tests and
    // could make real, billable MX calls.
    static FlowLedgerApiFactory()
    {
        Environment.SetEnvironmentVariable("Mx__Enabled", "false");
        // Readiness results are cached for 5 s in production; tests stop and start the database and need the live answer.
        Environment.SetEnvironmentVariable("Health__CacheSeconds", "0");
    }

    /// <summary>Set <c>FLOWLEDGER_TEST_COLUMN_ENCRYPTION=1</c> to run the whole Api suite with ADR 0023 column encryption on (KEK in config, directory store as the key store).</summary>
    public static bool ColumnEncryptionOn { get; } = Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_COLUMN_ENCRYPTION") == "1" || Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_TRANSACTION_TEXT") == "1" || OwnedTextOn;

    /// <summary>
    /// Set <c>FLOWLEDGER_TEST_TRANSACTION_TEXT=1</c> to run the whole Api suite with transaction text encryption on (issue #296). It implies column encryption and the
    /// blind fingerprint, which the host requires before it accepts the flag.
    /// </summary>
    public static bool TransactionTextOn { get; } = Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_TRANSACTION_TEXT") == "1";

    /// <summary>Set <c>FLOWLEDGER_TEST_OWNED_TEXT=1</c> to run the whole Api suite with owned row text encryption on (issue #310: split notes and valuation notes). It implies column encryption.</summary>
    public static bool OwnedTextOn { get; } = Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_OWNED_TEXT") == "1";

    /// <summary>Set <c>FLOWLEDGER_TEST_BLIND_FINGERPRINT=1</c> to run the whole Api suite with the blind (HMAC) transaction fingerprint on (same key setup as <see cref="ColumnEncryptionOn"/>).</summary>
    public static bool BlindFingerprintOn { get; } = Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_BLIND_FINGERPRINT") == "1" || Environment.GetEnvironmentVariable("FLOWLEDGER_TEST_TRANSACTION_TEXT") == "1";

    public static readonly Guid DemoTenantId = new("00000000-0000-0000-0000-000000000001");

    /// <summary>Connection string of the test container, for tests that must tweak rows directly (e.g. expire a link code).</summary>
    public string ConnectionString => _postgres.GetConnectionString();

    protected Task StopPostgresAsync() => _postgres.StopAsync();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        if (ColumnEncryptionOn || BlindFingerprintOn)
        {
            // ADR 0023 P4 suite-wide switch: the real directory store (its own database on the same server) holds the tenant DEKs.
            await using var admin = new NpgsqlConnection(_postgres.GetConnectionString());
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand("CREATE DATABASE flowledger_directory", admin);
            await create.ExecuteNonQueryAsync();

            // Program reads these flags eagerly (AddInfrastructure(builder.Configuration)) before ConfigureAppConfiguration below is applied, so the
            // in-memory values alone leave the features unregistered (the cipher is then missing and the suite silently runs with the flags off).
            // Environment variables are in the builder from the start, so the same values are mirrored there.
            // Every flag is mirrored, the column-encryption ones included. Each extra host the Security tests start in this process builds its own
            // interceptor singletons, and EF's "more than twenty service providers" error used to fail 18 unrelated tests; ConfigureWebHost below
            // silences that one warning for the test hosts only, which is what makes the suite-wide switch effective.
            foreach (var (key, value) in ProtectionSettings(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "flowledger_directory" }.ConnectionString))
            {
                Environment.SetEnvironmentVariable(key.Replace(":", "__", StringComparison.Ordinal), value);
            }
        }

        // Apply migrations using a standalone context with a NULL tenant context, so it
        // works regardless of environment (HeaderTenantContext would fail closed with no
        // HttpContext) and without starting the host's hosted services.
        await using var ctx = CreateMigrationDbContext();
        await ctx.Database.MigrateAsync();

        // Initialize Respawn for between-test resets.
        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync();
        _respawner = await Respawner.CreateAsync(conn, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Postgres,
            TablesToIgnore = [new Respawn.Graph.Table("__EFMigrationsHistory")]
        });
    }

    public new async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await base.DisposeAsync();
        if (Directory.Exists(_objectStoragePath))
        {
            Directory.Delete(_objectStoragePath, recursive: true);
        }
    }

    /// <summary>Resets the database to a clean state. Call at the start of each test.</summary>
    public async Task ResetAsync()
    {
        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync();
        await _respawner.ResetAsync(conn);
    }

    /// <summary>The clock the host under test reads (its injected <see cref="TimeProvider"/>): use it, not the wall clock, when a test must agree with the server on "now".</summary>
    public DateTimeOffset ServerNow => Services.GetRequiredService<TimeProvider>().GetUtcNow();

    /// <summary>Today (UTC) as the host sees it.</summary>
    public DateOnly ServerToday => DateOnly.FromDateTime(ServerNow.UtcDateTime);

    /// <summary>Creates an HttpClient pre-configured with the test API key and demo tenant header.</summary>
    public HttpClient CreateAuthenticatedClient(Guid? tenantId = null) => Authenticate(CreateClient(), tenantId);

    /// <summary>Adds the test API key and tenant header to a client of this factory or of a host derived from it (e.g. <see cref="WithClock"/>).</summary>
    public static HttpClient Authenticate(HttpClient client, Guid? tenantId = null)
    {
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {DevApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", (tenantId ?? DemoTenantId).ToString());
        return client;
    }

    /// <summary>
    /// A host on the same database whose injected <see cref="TimeProvider"/> is <paramref name="clock"/>, for tests whose outcome depends on the
    /// date (tax years, month boundaries) and so must not follow the real calendar. Dispose it when the test is done.
    /// </summary>
    public WebApplicationFactory<Program> WithClock(TimeProvider clock) =>
        WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton(clock)));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        // One interceptor singleton per host means one EF service provider per host; a test process starts dozens of hosts. Not a product concern (one host).
        builder.ConfigureServices(services => services.ConfigureDbContext<FlowLedger.Infrastructure.Persistence.FlowLedgerDbContext>(
            options => options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))));

        builder.ConfigureAppConfiguration((_, config) =>
        {
            // Supply the connection string early so AddInfrastructure's
            // GetConnectionString("flowledger") resolves to the test container,
            // plus the test API key and a disabled MX provider.
            if (ColumnEncryptionOn || BlindFingerprintOn)
            {
                config.AddInMemoryCollection(ProtectionSettings(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "flowledger_directory" }.ConnectionString));
            }

            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:flowledger"] = _postgres.GetConnectionString(),
                ["Api:Key"] = DevApiKey,
                ["Mx:Enabled"] = "false",
                ["SimulatedProvider:WebhookSecret"] = WebhookSecret,
                ["ObjectStorage:RootPath"] = _objectStoragePath,
                ["HomeAssistant:EncryptionKey"] = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 7)).ToArray()),
            });
        });
    }

    /// <summary>The ADR 0023 suite-wide switch settings: envelope cipher with a fixed KEK, the real directory store, and the feature flags under test.</summary>
    private static Dictionary<string, string?> ProtectionSettings(string directoryConnectionString) => new()
    {
        ["TenantEncryption:Enabled"] = "true",
        ["TenantEncryption:Kek"] = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 31)).ToArray()),
        ["TenantProtection:Directory"] = "true",
        ["TenantProtection:DirectoryKey"] = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 61)).ToArray()),
        ["ConnectionStrings:directory"] = directoryConnectionString,
        ["TenantProtection:ColumnEncryption"] = ColumnEncryptionOn ? "true" : "false",
        ["TenantProtection:BlindFingerprint"] = BlindFingerprintOn ? "true" : "false",
        ["TenantProtection:TransactionTextEncryption"] = TransactionTextOn ? "true" : "false",
        ["TenantProtection:OwnedTextEncryption"] = OwnedTextOn ? "true" : "false",
    };

    private FlowLedgerDbContext CreateMigrationDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<FlowLedgerDbContext>();
        optionsBuilder.UseNpgsql(_postgres.GetConnectionString(), npgsql =>
            npgsql.MigrationsAssembly(typeof(FlowLedgerDbContext).Assembly.GetName().Name));

        // Null tenant context → no query filters / no tenant resolution required.
        return new FlowLedgerDbContext(optionsBuilder.Options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
    }

    private sealed class NoOpDomainEventDispatcher : IDomainEventDispatcher
    {
        public Task DispatchAsync(IReadOnlyList<IDomainEvent> events, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
