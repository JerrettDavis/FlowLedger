using FlowLedger.Application.Abstractions;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Events;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Storage;
using FlowLedger.Infrastructure.Sync;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure;

/// <summary>
/// Infrastructure service registration extension. Called from the API and Worker hosts.
/// </summary>
public static partial class DependencyInjection
{
    /// <summary>
    /// Registers EF Core, PostgreSQL, repositories, provider wiring, and sync service.
    /// </summary>
    /// <param name="services">The service collection to add services to.</param>
    /// <param name="configuration">Application configuration (used for connection strings).</param>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        AttachHouseholdTenantSource(services, configuration);
        AddCategorizationAndLocalAi(services, configuration);
        AddPersistence(services, configuration);
        AddConnectors(services, configuration);
        AddQueryTranslator(services, configuration);
        AddAssetFeeds(services, configuration);
        AddSyncPipeline(services, configuration);
        AddHostWideStores(services, configuration);
        AddTenantStores(services);
        AddOutboundIntegrations(services, configuration);
        AddBackups(services, configuration);
        AddStorageAndHealth(services, configuration);
        services.AddPostgresVersionGuard();
        FlowLedger.Infrastructure.Encryption.TenantEncryptionRegistration.AddTenantEncryption(services, configuration); // ADR 0023 P1; no-op while TenantEncryption:Enabled is false

        FlowLedger.Infrastructure.TenantDirectory.TenantDirectoryRegistration.AddTenantDirectory(services, configuration); // ADR 0023 P2; no-op while TenantProtection:Directory is false
        FlowLedger.Infrastructure.Encryption.Columns.ColumnEncryptionRegistration.AddColumnEncryption(services, configuration); // ADR 0023 P4; no-op while TenantProtection:ColumnEncryption is false
        FlowLedger.Infrastructure.Encryption.Columns.BlindFingerprintRegistration.AddBlindFingerprint(services, configuration); // ADR 0023 P4 follow-up; identity while TenantProtection:BlindFingerprint(Read) are false

        FlowLedger.Infrastructure.Encryption.KeyLifecycleRegistration.AddKeyLifecycle(services, configuration); // ADR 0023 P6 operator commands; no-op unless the envelope cipher and the directory are on
        FlowLedger.Infrastructure.AccountLifecycle.AccountLifecycleRegistration.AddAccountLifecycle(services, configuration); // #316 self-service deletion; options only while AccountLifecycle:SelfDelete:Enabled is false

        return services;
    }

    /// <summary>
    /// #135: a configuration source (added last, so it would win, but it holds a value only when no household tenant id is configured) through which the
    /// generated household id reaches the synchronous <see cref="TenancySettings.Legacy"/> readers. Skipped when the configuration is not a mutable builder.
    /// </summary>
    private static void AttachHouseholdTenantSource(IServiceCollection services, IConfiguration configuration)
    {
        var provider = new HouseholdTenantConfigProvider();
        if (configuration is IConfigurationBuilder builder)
        {
            builder.Add(provider);
        }

        services.AddSingleton(provider);
    }

    /// <summary>ML categorizer tuning and the in-process local AI stack.</summary>
    private static void AddCategorizationAndLocalAi(IServiceCollection services, IConfiguration configuration)
    {
        // ML categorizer tuning ("Categorization:MlThreshold" / ":SuggestionFloor"); defaults keep auto-apply off.
        services.AddOptions<FlowLedger.Application.Features.Categories.CategorizationOptions>()
            .BindConfiguration(FlowLedger.Application.Features.Categories.CategorizationOptions.SectionName)
            .Validate(o => double.IsFinite(o.MlThreshold) && double.IsFinite(o.SuggestionFloor), "Categorization thresholds must be finite numbers.")
            .ValidateOnStart();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<FlowLedger.Application.Features.Categories.CategorizationOptions>(services);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FlowLedger.Application.Features.Categories.CategorizationOptions>>().Value);

        // ── Local AI (in-process embeddings; no external server) ─────────────────
        services.AddOptions<FlowLedger.Application.Features.LocalAi.LocalAiOptions>()
            .BindConfiguration(FlowLedger.Application.Features.LocalAi.LocalAiOptions.SectionName)
            .Validate(o => o.Neighbours > 0 && o.MaxTextsPerRequest > 0 && o.DownloadInactivityTimeout > TimeSpan.Zero,
                "LocalAi:Neighbours, MaxTextsPerRequest and DownloadInactivityTimeout must be positive.")
            .ValidateOnStart();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<FlowLedger.Application.Features.LocalAi.LocalAiOptions>(services);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FlowLedger.Application.Features.LocalAi.LocalAiOptions>>().Value);
        // No auto-redirect + connect-time IP guard (public addresses only): LocalModelManager validates every redirect hop itself.
        services.AddHttpClient(FlowLedger.Infrastructure.Ai.Local.LocalModelManager.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(30))
            .ConfigurePrimaryHttpMessageHandler(FlowLedger.Infrastructure.Outbound.HomeAssistantWebhookSender.CreateHandler);
        services.AddSingleton<FlowLedger.Infrastructure.Ai.Local.LocalModelManager>();
        services.AddSingleton<FlowLedger.Application.Abstractions.ILocalAiModels>(sp => sp.GetRequiredService<FlowLedger.Infrastructure.Ai.Local.LocalModelManager>());
        services.AddSingleton<FlowLedger.Infrastructure.Ai.Local.LlamaSharpLocalLlm>();
        services.AddSingleton<FlowLedger.Application.Abstractions.ILocalLlm>(sp => sp.GetRequiredService<FlowLedger.Infrastructure.Ai.Local.LlamaSharpLocalLlm>());
        services.AddSingleton<FlowLedger.Infrastructure.Ai.Local.SwitchingTextEmbedder>();
        services.AddSingleton<FlowLedger.Application.Abstractions.ITextEmbedder>(sp => sp.GetRequiredService<FlowLedger.Infrastructure.Ai.Local.SwitchingTextEmbedder>());
        services.AddSingleton<FlowLedger.Application.Abstractions.ILocalAiRuntime>(sp => sp.GetRequiredService<FlowLedger.Infrastructure.Ai.Local.SwitchingTextEmbedder>());
    }

    /// <summary>EF Core context, domain-event dispatch, repositories and configuration (#108).</summary>
    private static void AddPersistence(IServiceCollection services, IConfiguration configuration)
    {
        // ── Database ────────────────────────────────────────────────────────────
        // The Aspire Postgres resource is named "flowledger" in AppHost.cs.
        // Aspire injects the connection string under the key "ConnectionStrings:flowledger".
        // One bounded, named NpgsqlDataSource per host: the request contexts, the host-wide stores and the singletons all draw from the same
        // pool (Database:MaxPoolSize, timeouts, Application Name), so connection use no longer scales with the number of stores (#180).
        services.AddSingleton(_ =>
        {
            var connectionString = configuration.GetConnectionString("flowledger")
                ?? throw new InvalidOperationException(
                    "Required connection string 'flowledger' was not found. " +
                    "Ensure the Aspire Postgres resource is configured and the " +
                    "connection string is injected via Aspire service defaults.");
            return DatabaseDataSource.Create(connectionString, DatabaseConnectionOptions.From(configuration));
        });

        services.AddSingleton(sp => new HostDb(sp.GetRequiredService<Npgsql.NpgsqlDataSource>()));

        // ADR 0023 P3: Postgres row-level security as a second, independent tenant barrier. Off by default; with the flag off nothing
        // below is registered and no connection or query changes.
        var rowLevelSecurity = FlowLedger.Infrastructure.Persistence.Rls.RowLevelSecurityOptions.IsEnabled(configuration);
        if (rowLevelSecurity)
        {
            services.AddSingleton<FlowLedger.Infrastructure.Persistence.Rls.TenantRlsConnectionInterceptor>();
        }

        // ADR 0023 P4: per-column envelope encryption of the catalog columns. Off by default; with the flag off no interceptor is added.
        var columnEncryption = FlowLedger.Infrastructure.Encryption.Columns.ColumnEncryptionRegistration.IsEnabled(configuration);

        // ADR 0023 P5: sharding. Off by default; with the flag off the one shared data source below is the only ledger database and nothing
        // is looked up. On: the tenant directory maps tenant -> shard and each request context is built on its tenant's shard.
        var sharding = FlowLedger.Infrastructure.Sharding.ShardingSettings.IsEnabled(configuration);
        FlowLedger.Infrastructure.Sharding.ShardingSettings.From(configuration).Validate();
        services.AddSingleton(sp => new FlowLedger.Infrastructure.Sharding.LedgerShards(configuration, sp.GetRequiredService<Npgsql.NpgsqlDataSource>()));
        if (sharding)
        {
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<FlowLedger.Infrastructure.TenantDirectory.DirectoryTenantRefResolver>(services);
            services.AddSingleton<FlowLedger.Infrastructure.Sharding.ITenantShardResolver>(sp => new FlowLedger.Infrastructure.Sharding.DirectoryTenantShardResolver(
                sp.GetRequiredService<FlowLedger.Infrastructure.TenantDirectory.DirectoryDb>(),
                sp.GetRequiredService<FlowLedger.Infrastructure.TenantDirectory.DirectoryTenantRefResolver>(),
                sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>(),
                sp.GetRequiredService<TimeProvider>(),
                int.TryParse(configuration["TenantProtection:ShardCacheSeconds"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
                    ? TimeSpan.FromSeconds(seconds)
                    : null));
            services.AddSingleton(sp => new FlowLedger.Infrastructure.Sharding.ShardRouteGuard(
                sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.ITenantShardResolver>(), sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>()));
            services.AddSingleton(sp => new FlowLedger.Infrastructure.Sharding.ShardedContexts(
                sp,
                sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>(),
                sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.ITenantShardResolver>(),
                rowLevelSecurity,
                columnEncryption));
        }
        else
        {
            services.AddSingleton<FlowLedger.Infrastructure.Sharding.ITenantShardResolver, FlowLedger.Infrastructure.Sharding.SinglePrimaryShardResolver>();
        }

        services.AddDbContext<FlowLedgerDbContext>((serviceProvider, options) =>
        {
            var dataSource = sharding
                ? FlowLedger.Infrastructure.Sharding.ShardRouting.Route(options, serviceProvider)
                : serviceProvider.GetRequiredService<Npgsql.NpgsqlDataSource>();
            ConfigureLedgerContext(options, serviceProvider, dataSource, rowLevelSecurity, columnEncryption, sharding);
        });

        // ── Domain event dispatching ────────────────────────────────────────────
        // Events are written to the transactional outbox inside SaveChanges (#92) and delivered by OutboxProcessor
        // (run by the Worker), which resolves every IDomainEventHandler<TEvent> registration. The context no longer dispatches inline.
        services.AddScoped<IDomainEventDispatcher, NoOpDomainEventDispatcher>();
        services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.SectionName).ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<OutboxOptions>>().Value);
        services.AddScoped<OutboxProcessor>();
        services.AddScoped<FlowLedger.Application.Abstractions.IOutbox, EfOutbox>();
        services.AddScoped<FlowLedger.Application.Abstractions.IRowVersionGuard, EfRowVersionGuard>();

        // Auto-register all IDomainEventHandler<> implementations in this assembly.
        var infrastructureAssembly = typeof(DependencyInjection).Assembly;
        foreach (var type in infrastructureAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }))
        {
            foreach (var iface in type.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)))
            {
                services.AddScoped(iface, type);
            }
        }

        // ── Repositories ────────────────────────────────────────────────────────
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddHttpClient<FlowLedger.Application.Features.Strategies.IMarketRateProvider, FlowLedger.Infrastructure.Strategies.FredMarketRateProvider>(c => c.DefaultRequestHeaders.UserAgent.ParseAdd("FlowLedger-RateFetcher/1.0"));
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        // SQL GROUP BY aggregation for the dashboard (#160); the handler falls back to the query engine when this is not registered.
        services.AddScoped<FlowLedger.Application.Features.Query.ITransactionAggregateStore, EfTransactionAggregateStore>();
        services.AddScoped<FlowLedger.Application.Features.Query.TransactionAggregates>();
        services.AddScoped<FlowLedger.Application.Features.Insights.IBreakdownStore, EfBreakdownStore>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<IAssetRepository, AssetRepository>();
        services.AddScoped<IRecurringFlowRepository, RecurringFlowRepository>();
        services.AddScoped<IPlannedOccurrenceRepository, PlannedOccurrenceRepository>();
        services.AddScoped<ISyncCursorStore, EfSyncCursorStore>();
        services.AddScoped<IProviderConnectionStore, EfProviderConnectionStore>();
        if (sharding)
        {
            // Unauthenticated webhooks carry no tenant, so the owner is looked up on every shard (never through the request-scoped, tenant-routed context).
            services.AddScoped<IWebhookTenantResolver>(sp =>
            {
                var contexts = sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.ShardedContexts>();
                return new EfWebhookTenantResolver(() => [.. contexts.Shards.Names.Select(contexts.Unscoped)]);
            });
            // A revoked plugin host disconnects every tenant's connection to it, on every shard (operator decision; never the request's tenant context).
            services.AddScoped<FlowLedger.Application.Features.Integrations.Hosts.IPluginHostRevocation>(sp =>
            {
                var contexts = sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.ShardedContexts>();
                return new FlowLedger.Infrastructure.Integrations.EfPluginHostRevocation(() => [.. contexts.Shards.Names.Select(contexts.Unscoped)], sp.GetRequiredService<TimeProvider>());
            });
        }
        else
        {
            services.AddScoped<IWebhookTenantResolver>(sp => new EfWebhookTenantResolver(sp.GetRequiredService<DbContextOptions<FlowLedgerDbContext>>()));
            services.AddScoped<FlowLedger.Application.Features.Integrations.Hosts.IPluginHostRevocation>(sp =>
            {
                var options = sp.GetRequiredService<DbContextOptions<FlowLedgerDbContext>>();
                return new FlowLedger.Infrastructure.Integrations.EfPluginHostRevocation(
                    () => [new FlowLedgerDbContext(options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance)], sp.GetRequiredService<TimeProvider>());
            });
        }
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System); // one injectable clock for handlers and sync (#127); tests replace it
        services.AddOptions<SyncRetryOptions>()
            .BindConfiguration(SyncRetryOptions.SectionName)
            .Validate(o => o.BaseDelay > TimeSpan.Zero && o.MaxDelay >= o.BaseDelay && o.MaxRetryAfter > TimeSpan.Zero && o.MaxRetryableFailures > 0 && o.MaxBoundedFailures > 0,
                "Sync:Retry delays must be positive, MaxDelay at least BaseDelay, and the failure caps positive.")
            .ValidateOnStart();
        services.AddSingleton(sp => new SyncRetryPolicy(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<SyncRetryOptions>>().Value));
        services.AddScoped(sp => new SyncAttemptGate(sp.GetRequiredService<IProviderConnectionStore>(), sp.GetRequiredService<SyncRetryPolicy>(),
            sp.GetService<FlowLedger.Application.Features.Integrations.Plugins.IPluginRegistry>() ?? FlowLedger.Infrastructure.Integrations.PluginSecretPurpose.Default));
        services.AddScoped<IConnectorStatusReader, FlowLedger.Infrastructure.Sync.ConnectorStatusReader>();
        services.AddScoped<FlowLedger.Application.Abstractions.ISavedReportStore, FlowLedger.Infrastructure.Reports.EfSavedReportStore>();
        services.AddScoped<FlowLedger.Application.Abstractions.IBillSheetStore, FlowLedger.Infrastructure.Reports.EfBillSheetStore>();

        // ── Configuration ───────────────────────────────────────────────────
        // Register IConfiguration so that .BindConfiguration() (used by AddOptions) can resolve
        // it from DI. ASP.NET Core hosts pre-register this; bare ServiceCollection test setups
        // do not, so we register it here idempotently.
        if (!services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            services.AddSingleton<IConfiguration>(configuration);
        }
    }

    /// <summary>The one place a ledger context's options are assembled: RLS and column-encryption interceptors, the shard's data source, retry.</summary>
    internal static void ConfigureLedgerContext(
        DbContextOptionsBuilder options, IServiceProvider serviceProvider, Npgsql.NpgsqlDataSource dataSource, bool rowLevelSecurity, bool columnEncryption, bool sharding = false)
    {
        if (sharding)
        {
            // A singleton: EF builds one internal service provider per distinct interceptor instance, so a per-context guard would be rebuilt per request.
            options.AddInterceptors(serviceProvider.GetRequiredService<FlowLedger.Infrastructure.Sharding.ShardRouteGuard>());
        }

        if (rowLevelSecurity)
        {
            options.AddInterceptors(serviceProvider.GetRequiredService<FlowLedger.Infrastructure.Persistence.Rls.TenantRlsConnectionInterceptor>());
        }

        if (columnEncryption)
        {
            FlowLedger.Infrastructure.Encryption.Columns.ColumnEncryptionRegistration.AddColumnEncryption(options, serviceProvider);
        }

        options.UseNpgsql(dataSource, npgsql =>
        {
            npgsql.MigrationsAssembly(typeof(FlowLedgerDbContext).Assembly.GetName().Name);
            npgsql.EnableRetryOnFailure(maxRetryCount: 5);
        });

        // Enable sensitive data logging only in Development — never in Production.
#if DEBUG
        options.EnableSensitiveDataLogging(false);
#endif
        options.EnableDetailedErrors(false);
    }

    /// <summary>
    /// Key ring for secrets stored at rest (#156). Seals with <c>Secrets:EncryptionKey</c>, else the first configured legacy key;
    /// opens with that key plus <c>Secrets:EncryptionKeyPrevious</c> (comma separated) plus every legacy key, so rows written
    /// before the v2 envelope (or before a rotation) stay readable.
    /// </summary>
    internal static FlowLedger.Infrastructure.DataSafety.SecretKeyRing SecretsKeyRing(IConfiguration configuration, params string[] legacyKeys)
    {
        var legacy = legacyKeys.Select(k => configuration[k]).ToArray();
        var current = configuration["Secrets:EncryptionKey"];
        if (string.IsNullOrWhiteSpace(current))
        {
            current = legacy.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        }

        return FlowLedger.Infrastructure.DataSafety.SecretKeyRing.From(current, [configuration["Secrets:EncryptionKeyPrevious"], .. legacy]);
    }

    /// <summary>Object storage, raw payload archive and readiness checks.</summary>
    private static void AddStorageAndHealth(IServiceCollection services, IConfiguration configuration)
    {
        FlowLedger.Infrastructure.Configuration.FlowLedgerOptionsExtensions.AddFlowLedgerTypedOptions(services, configuration);

        // ── Object storage ──────────────────────────────────────────────────────
        services.AddOptions<ObjectStorageOptions>()
            .Bind(configuration.GetSection(ObjectStorageOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.RootPath), "ObjectStorage:RootPath must not be empty.")
            .ValidateOnStart();
        services.AddSingleton<LocalDiskObjectStorage>();
        services.AddSingleton<IObjectStorage>(sp => sp.GetRequiredService<LocalDiskObjectStorage>());
        services.AddSingleton<IObjectStorageBrowser>(sp => sp.GetRequiredService<LocalDiskObjectStorage>());
        // Raw archive (#142): tenant-partitioned keys; sealing and retention are opt-in (Storage:EncryptionKey, Storage:RawArchiveRetentionDays).
        services.AddSingleton(RawArchiveSettings.From(configuration));
        services.AddSingleton<IRawPayloadArchive, ObjectStorageRawPayloadArchive>();
        services.AddSingleton(sp => new RawArchiveMaintenance(
            sp.GetRequiredService<IObjectStorage>(), sp.GetRequiredService<IObjectStorageBrowser>(), sp.GetRequiredService<RawArchiveSettings>()));
        services.AddSingleton<FlowLedger.Integrations.Abstractions.IRawPayloadDecryptor>(sp => sp.GetRequiredService<RawArchiveMaintenance>());
        services.AddSingleton<FlowLedger.Application.Features.Users.ITenantFileEraser>(sp => sp.GetRequiredService<RawArchiveMaintenance>());

        // Readiness probes (/ready): Postgres + migrations, Redis (if configured), backup freshness.
        FlowLedger.Infrastructure.Health.ReadinessHealthExtensions.AddFlowLedgerReadinessChecks(services);
    }
}
