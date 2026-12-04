using FlowLedger.Application;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Worker.Jobs;
using FlowLedger.Worker.Scheduling;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quartz;

namespace FlowLedger.Worker;

/// <summary>
/// Centralises worker host configuration so both <c>Program.cs</c> and the test suite
/// can build a fully wired host without duplicating DI setup.
/// </summary>
internal static class WorkerHostBuilderFactory
{
    /// <summary>
    /// Applies all service registrations to <paramref name="builder"/>.
    /// Called from <c>Program.cs</c> and may also be called from tests.
    /// </summary>
    public static void Configure(IHostApplicationBuilder builder)
    {
        // Fail fast with every configuration problem listed (bad cron, missing connection string, placeholder secrets).
        WorkerConfigValidator.ValidateOrThrow(builder.Configuration, builder.Environment.EnvironmentName);

        // ── Service defaults (OpenTelemetry, health checks, service discovery) ─
        builder.AddServiceDefaults();

        // ── Application + Infrastructure (identical to API) ───────────────────
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddDataEnvironmentGuard();

        // ── Tenant (background jobs have no request to resolve one from) ──────
        // TryAdd: tests and future multi-tenant fan-out can register their own first/after.
        var workerTenant = Guid.TryParse(builder.Configuration["Worker:TenantId"], out var configuredTenant)
            ? configuredTenant
            : ConfiguredTenantContext.DemoTenantId;
        builder.Services.AddScoped(_ => new ConfiguredTenantContext(workerTenant));
        builder.Services.TryAddScoped<FlowLedger.SharedKernel.ITenantContext>(sp => sp.GetRequiredService<ConfiguredTenantContext>());

        // ── Job schedule options ──────────────────────────────────────────────
        builder.Services.Configure<JobScheduleOptions>(
            builder.Configuration.GetSection(JobScheduleOptions.SectionName));

        // ── Quartz ───────────────────────────────────────────────────────────
        builder.Services.AddQuartz(q =>
        {
            // Build-time resolution of options so the trigger can reference the cron expression.
            // At compose time the options may not yet be validated, so we read the raw config.
            var schedSection = builder.Configuration.GetSection(JobScheduleOptions.SectionName);
            var enabled = schedSection.GetValue("Enabled", defaultValue: true);
            var cron = schedSection.GetValue("CronExpression", defaultValue: "0 0 12 * * ?")!;

            var jobKey = new JobKey(nameof(ScheduledSyncJob), "FlowLedger");
            q.AddJob<ScheduledSyncJob>(opts => opts.WithIdentity(jobKey).StoreDurably());

            if (enabled)
            {
                q.AddTrigger(opts => opts
                    .ForJob(jobKey)
                    .WithIdentity($"{nameof(ScheduledSyncJob)}-trigger", "FlowLedger")
                    .WithCronSchedule(cron, c => c.WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)));
            }

            // Daily verified backup (+ restore drill + off-site copy). Default 03:15 local; Backup:Enabled=false disables.
            var backupEnabled = builder.Configuration.GetValue("Backup:Enabled", defaultValue: true);
            var backupCron = builder.Configuration.GetValue("Backup:CronExpression", defaultValue: "0 15 3 * * ?")!;
            var backupKey = new JobKey(nameof(ScheduledBackupJob), "FlowLedger");
            q.AddJob<ScheduledBackupJob>(opts => opts.WithIdentity(backupKey).StoreDurably());
            if (backupEnabled)
            {
                q.AddTrigger(opts => opts
                    .ForJob(backupKey)
                    .WithIdentity($"{nameof(ScheduledBackupJob)}-trigger", "FlowLedger")
                    .WithCronSchedule(backupCron, c => c.WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)));
            }

            // Monthly home/real-estate revaluation from the configured appraisal feed (no-op when no feed is enabled).
            var valEnabled = builder.Configuration.GetValue("AssetValuation:AutoRefresh:Enabled", defaultValue: true);
            var valCron = builder.Configuration.GetValue("AssetValuation:AutoRefresh:CronExpression", defaultValue: "0 0 4 1 * ?")!;
            var valKey = new JobKey(nameof(ScheduledAssetValuationJob), "FlowLedger");
            q.AddJob<ScheduledAssetValuationJob>(opts => opts.WithIdentity(valKey).StoreDurably());
            if (valEnabled)
            {
                q.AddTrigger(opts => opts
                    .ForJob(valKey)
                    .WithIdentity($"{nameof(ScheduledAssetValuationJob)}-trigger", "FlowLedger")
                    .WithCronSchedule(valCron, c => c.WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)));
            }

            // #316: purge accounts whose deletion grace period has ended. Absent entirely unless AccountLifecycle:SelfDelete:Enabled (default off).
            if (builder.Configuration.GetValue("AccountLifecycle:SelfDelete:Enabled", defaultValue: false))
            {
                var purgeCron = builder.Configuration.GetValue("AccountLifecycle:SelfDelete:PurgeCronExpression", defaultValue: "0 25 * * * ?")!;
                var purgeKey = new JobKey(nameof(ScheduledAccountPurgeJob), "FlowLedger");
                q.AddJob<ScheduledAccountPurgeJob>(opts => opts.WithIdentity(purgeKey).StoreDurably());
                q.AddTrigger(opts => opts
                    .ForJob(purgeKey)
                    .WithIdentity($"{nameof(ScheduledAccountPurgeJob)}-trigger", "FlowLedger")
                    .WithCronSchedule(purgeCron, c => c.WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)));
            }

            // Home Assistant alert push (hourly by default). A no-op for households that have not enabled sharing.
            var haEnabled = builder.Configuration.GetValue("HomeAssistant:Enabled", defaultValue: true);
            var haCron = builder.Configuration.GetValue("HomeAssistant:CronExpression", defaultValue: "0 5 * * * ?")!;
            var haKey = new JobKey(nameof(ScheduledHomeAssistantJob), "FlowLedger");
            q.AddJob<ScheduledHomeAssistantJob>(opts => opts.WithIdentity(haKey).StoreDurably());
            if (haEnabled)
            {
                q.AddTrigger(opts => opts
                    .ForJob(haKey)
                    .WithIdentity($"{nameof(ScheduledHomeAssistantJob)}-trigger", "FlowLedger")
                    .WithCronSchedule(haCron, c => c.WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)));
            }
        });

        // Every run is logged, counted and kept in a bounded in-memory history; a Postgres advisory lock per job keeps
        // two worker processes (rolling deploy, accidental second replica) from running the same job at once.
        builder.Services.AddSingleton<JobRunHistory>();
        builder.Services.AddSingleton<JobExclusion>();
        builder.Services.AddSingleton(JobFireGateOptions.From(builder.Configuration));
        builder.Services.AddSingleton<JobFireGate>();
        builder.Services.AddSingleton<JobRunRecorder>();
        builder.Services.AddSingleton(JobRetryOptions.From(builder.Configuration));
        builder.Services.AddSingleton<JobRetryScheduler>();
        builder.Services.AddSingleton<JobRunListener>();
        builder.Services.AddSingleton<JobExclusionTriggerListener>();
        builder.Services.AddQuartz(q =>
        {
            q.AddJobListener<JobRunListener>();
            q.AddTriggerListener<JobExclusionTriggerListener>();
        });

        // Trace the run itself (JobTrace), Quartz's own firing/execute spans, and the Npgsql command spans that EF Core's queries produce.
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing
                .AddSource(JobTrace.SourceName)
                .AddSource(Quartz.Diagnostics.QuartzInstrumentation.ActivitySourceName))
            .WithMetrics(metrics => metrics.AddMeter(Quartz.Diagnostics.QuartzInstrumentation.MeterName));

        builder.Services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);
        // After the scheduler has started: run once for a cron fire time missed while no worker was up, then keep the persisted marks (#187).
        builder.Services.AddHostedService<JobCatchUpService>();
        builder.Services.AddHostedService<WorkerHeartbeat>();

        // Transactional outbox dispatcher (#92): delivers committed domain events to handlers with retry and dead-lettering.
        builder.Services.AddHostedService<OutboxDispatcherService>();
    }

    /// <summary>
    /// Creates a fully configured <see cref="IHost"/> for integration/DI tests.
    /// Callers are responsible for disposing the returned host.
    /// </summary>
    public static IHost BuildTestHost(Action<IHostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            // Suppress the Aspire connection-string requirement during tests.
            EnvironmentName = "Testing",
        });

        configure?.Invoke(builder);

        Configure(builder);

        return builder.Build();
    }
}
