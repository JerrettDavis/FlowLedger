using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Outbound;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure;

// Store, outbound-integration and backup registration groups (#108).
public static partial class DependencyInjection
{
    private const string ConnectionName = "flowledger";

    private static string HostConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString(ConnectionName)
        ?? throw new InvalidOperationException("Required connection string 'flowledger' was not found.");

    /// <summary>Host-wide stores (not tenant-filtered): users, tenants, erasure, webhook replay, provider call ledger, audit log, job history.</summary>
    private static void AddHostWideStores(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp =>
            new EfUserDirectory(sp.GetRequiredService<HostDb>(), TenancySettings.Legacy(configuration), TenancySettings.Roles(configuration)));
        services.AddSingleton<FlowLedger.Application.Features.Users.IUserDirectory>(sp => sp.GetRequiredService<EfUserDirectory>());
        services.AddSingleton<FlowLedger.Application.Features.Users.ITenantRoleDirectory>(sp => sp.GetRequiredService<EfUserDirectory>());
        services.AddSingleton(TenancySettings.Roles(configuration));
        services.AddSingleton<FlowLedger.Application.Abstractions.IWebhookReplayStore>(sp =>
            new EfWebhookReplayStore(sp.GetRequiredService<HostDb>()));
        services.AddSingleton<FlowLedger.Application.Features.Users.ITenantRegistry>(sp =>
            new EfTenantRegistry(sp.GetRequiredService<HostDb>()));
        services.AddScoped<FlowLedger.Application.Features.Users.ITenantErasure>(sp =>
            new EfTenantErasure(
                sp.GetRequiredService<FlowLedgerDbContext>(),
                TenancySettings.Legacy(configuration).LegacyTenantId,
                sp.GetServices<FlowLedger.Application.Features.Users.ITenantFileEraser>(),
                sp.GetService<FlowLedger.Infrastructure.Sharding.ShardedContexts>(), // null (sharding off): erase on the caller's own context
                sp.GetService<FlowLedger.Infrastructure.HostStores.IRetiredLedgerIds>())); // null (directory off): nothing was re-keyed
        services.AddScoped<FlowLedger.Application.Features.Users.ITenantProviderRevocation, FlowLedger.Infrastructure.Sync.ProviderTenantRevocation>();

        // Provider call ledger (append-only; feeds budgets + the usage page).
        services.AddSingleton<ProviderCallLedger>(sp => new ProviderCallLedger(sp.GetRequiredService<HostDb>()));
        services.AddSingleton<FlowLedger.Integrations.Abstractions.IProviderCallLedger>(sp => sp.GetRequiredService<ProviderCallLedger>());
        // Audit log of sensitive actions (append-only, host-wide EF table).
        services.AddSingleton<IAuditLog>(sp => new EfAuditLog(sp.GetRequiredService<HostDb>()));
        // Durable background job run history (host-wide EF table; worker writes, API reads).
        services.AddSingleton<IJobRunStore>(sp => new EfJobRunStore(sp.GetRequiredService<HostDb>()));
        // Fire-time claims so a missed or duplicated cron slot is detected across replicas and restarts (#187).
        services.AddSingleton<IJobFireMarks>(sp => new EfJobFireMarks(sp.GetRequiredService<HostDb>(), sp.GetService<TimeProvider>()));
        // Operator setup wizard (#297): host-wide persisted state, host facts and read-only probes.
        FlowLedger.Infrastructure.Setup.SetupRegistration.AddSetupWizard(services, configuration);
    }

    /// <summary>Per-tenant stores (EF: tenant filter + guard).</summary>
    private static void AddTenantStores(IServiceCollection services)
    {
        services.AddScoped<FlowLedger.Application.Features.Categories.ICategoryMaintenanceStore, EfCategoryMaintenanceStore>();
        services.AddScoped<FlowLedger.Application.Features.Categories.ICategoryRuleStore, EfCategoryRuleStore>();
        services.AddScoped<FlowLedger.Application.Features.Transactions.IMerchantAliasStore, EfMerchantAliasStore>();
        services.AddScoped<FlowLedger.Application.Features.Dashboard.ISuspiciousDismissalStore, EfSuspiciousDismissalStore>();
        services.AddScoped<FlowLedger.Application.Features.RecurringFlows.IRecurringDismissalStore, EfRecurringDismissalStore>();
        services.AddScoped<FlowLedger.Application.Features.Budgets.IBudgetStore, EfBudgetStore>();
        services.AddScoped<FlowLedger.Application.Features.Goals.IGoalStore, EfGoalStore>();
        // Account rates: per-tenant, ad-hoc table; part of every snapshot/export.
        services.AddScoped<FlowLedger.Application.Features.Strategies.IAccountRateStore, EfAccountRateStore>();
        services.AddScoped<FlowLedger.Application.Features.Tax.ITaxProfileStore, EfTaxProfileStore>();
    }

    /// <summary>Home Assistant sharing and the REST / SOAP / signed-webhook integrations (encrypted secrets, delivery log).</summary>
    private static void AddOutboundIntegrations(IServiceCollection services, IConfiguration configuration)
    {
        // Home Assistant: per-tenant settings + sent ledger; alerts only by default.
        services.AddScoped<FlowLedger.Application.Features.HomeAssistant.IHomeAssistantStore>(sp =>
            new EfHomeAssistantStore(
                sp.GetRequiredService<FlowLedgerDbContext>(),
                sp.GetRequiredService<FlowLedger.SharedKernel.ITenantContext>(),
                ring: SecretsKeyRing(configuration, "HomeAssistant:EncryptionKey")));
        services.AddHttpClient(HomeAssistantWebhookSender.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(HomeAssistantWebhookSender.CreateHandler)
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<FlowLedger.Application.Features.HomeAssistant.IHomeAssistantNetworkPolicy, HouseholdHomeAssistantNetworkPolicy>();
        services.AddSingleton<FlowLedger.Application.Features.HomeAssistant.IHomeAssistantSender, HomeAssistantWebhookSender>();

        // Optional SMTP channel for alerts (Alerts:Email:*, off by default, validated on start when enabled).
        services.AddSingleton<FlowLedger.Application.Features.Alerts.IAlertEmailSender, SmtpAlertEmailSender>();

        // Integrations: per-tenant definitions, encrypted secrets, delivery log.
        services.AddScoped<FlowLedger.Application.Features.Integrations.IIntegrationStore>(sp =>
            new EfIntegrationStore(
                sp.GetRequiredService<FlowLedgerDbContext>(),
                sp.GetRequiredService<FlowLedger.SharedKernel.ITenantContext>(),
                ring: SecretsKeyRing(configuration, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey")));
        foreach (var clientName in new[] { IntegrationTransport.HttpClientName, IntegrationTransport.LocalHttpClientName })
        {
            services.AddHttpClient(clientName)
                .ConfigurePrimaryHttpMessageHandler(HomeAssistantWebhookSender.CreateHandler)
                .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(20));
        }

        services.AddSingleton<FlowLedger.Application.Features.Integrations.IIntegrationTransport, IntegrationTransport>();
    }

    /// <summary>Scheduled backups (verified snapshot + restore drill + restic off-site) and data retention.</summary>
    private static void AddBackups(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ => BackupSettings.From(configuration));
        services.AddSingleton(_ => new BackupRunStore(HostConnectionString(configuration)));
        services.AddSingleton<FlowLedger.Application.Features.DataSafety.IDataSafetyReader, DataSafetyReader>();
        services.AddSingleton<FlowLedger.Application.Features.DataSafety.IDataArchive, DataArchive>();
        services.AddSingleton(sp => new BackupFailureNotifier(
            configuration,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Backup"),
            sp.GetService<IAuditLog>(),
            sp.GetService<FlowLedger.Application.Features.HomeAssistant.IHomeAssistantSender>()));
        // ADR 0023 P5: with sharding on, a backup cycle snapshots (and drills) every shard, and retention prunes every shard.
        services.AddSingleton(sp => new BackupRunner(
            HostConnectionString(configuration),
            sp.GetRequiredService<BackupSettings>(),
            sp.GetRequiredService<BackupRunStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Backup"),
            sp.GetRequiredService<BackupFailureNotifier>())
        {
            DrillConnection = configuration.GetConnectionString(FlowLedger.Infrastructure.Persistence.Rls.RowLevelSecurityOptions.DrillConnectionName),
            DirectoryDrillConnection = configuration.GetConnectionString(FlowLedger.Infrastructure.Persistence.Rls.RowLevelSecurityOptions.DirectoryDrillConnectionName),
            ShardDrillConnections = FlowLedger.Infrastructure.Persistence.Rls.RowLevelSecurityOptions.ShardDrillConnections(configuration),
            DirectoryConnection = sp.GetService<FlowLedger.Infrastructure.TenantDirectory.TenantDirectorySettings>() is { Enabled: true } directory ? directory.DirectoryConnection : null,
            ExtraShards = [.. sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>().All.Where(s => s.Name != FlowLedger.Infrastructure.Sharding.LedgerShards.Primary)],
        });
        // Issue #338 (c): the guided ADR 0014 duplicate-tenant cleanup (operator CLI only; nothing calls it at runtime).
        services.AddScoped(sp => new DuplicateTenantCleanup(
            new PostgresDuplicateTenantSource(sp.GetRequiredService<FlowLedger.Infrastructure.Persistence.HostDb>(), sp.GetRequiredService<FlowLedger.Application.Features.Users.ITenantErasure>()),
            sp.GetRequiredService<FlowLedger.Application.Features.Users.ITenantErasure>(),
            new RunnerBackupEvidence(sp.GetRequiredService<BackupRunStore>(), sp.GetRequiredService<BackupRunner>()),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new DataRetention(
            [.. sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>().All.Select(s => s.ConnectionString)], RetentionSettings.From(configuration)));
    }
}
