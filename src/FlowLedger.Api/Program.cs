using FlowLedger.Api;
using FlowLedger.Application;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Setup;
using FlowLedger.ServiceDefaults;

// One-shot schema migration (`dotnet FlowLedger.Api.dll --migrate`): the compose `migrate` service runs this and exits, so the
// long-running API need not auto-migrate in production (#195).
if (args.Contains(MigrateCommand.Flag))
{
    Environment.ExitCode = await MigrateCommand.RunAsync(args);
    return;
}

// One-shot tenant move between ledger shards (`--shard-move <tenantRef> <targetShard> [--dry-run]`, ADR 0023 P5).
if (args.Contains(ShardMoveCommand.Flag))
{
    Environment.ExitCode = await ShardMoveCommand.RunAsync(args);
    return;
}

// One-shot ledger tenant id re-key and its rollback (`--tenant-rekey <tenant_ref> [--rollback] [--dry-run]`, issue #315); a real run needs TenantProtection:LedgerRekey=true.
if (args.Contains(TenantRekeyCommand.Flag))
{
    Environment.ExitCode = await TenantRekeyCommand.RunAsync(args);
    return;
}

// One-shot KEK generation and escrow read-back (`--kek-escrow generate|verify --escrow-file F`, issue #338).
if (args.Contains(KekEscrowCommand.Flag))
{
    Environment.ExitCode = await KekEscrowCommand.RunAsync(args);
    return;
}

// One-shot guided cleanup of the ADR 0014 mirrored second tenant (`--duplicate-tenant-cleanup [--snapshot | --remove <tenant> --confirm <token>]`, issue #338).
if (args.Contains(DuplicateTenantCleanupCommand.Flag))
{
    Environment.ExitCode = await DuplicateTenantCleanupCommand.RunAsync(args);
    return;
}

// One-shot orchestrated production rollout (`--rollout [--apply] [--snapshot]`, issue #338): preflight, migrate, populate, backfill, verify, rollback artifact.
if (args.Contains(RolloutCommand.Flag))
{
    Environment.ExitCode = await RolloutCommand.RunAsync(args);
    return;
}

// One-shot directory population (`--directory-populate [--dry-run]`, ADR 0023 P2): read-only on the ledger, no web server.
if (args.Contains(DirectoryPopulateCommand.Flag))
{
    Environment.ExitCode = await DirectoryPopulateCommand.RunAsync(args);
    return;
}

// One-shot column encryption backfill / verify (`--column-encryption-backfill [--dry-run]`, `--column-encryption-verify`, ADR 0023 P4).
if (args.Contains(ColumnEncryptionCommand.BackfillFlag) || args.Contains(ColumnEncryptionCommand.VerifyFlag) || args.Contains(ColumnEncryptionCommand.DecryptAllFlag))
{
    Environment.ExitCode = await ColumnEncryptionCommand.RunAsync(args);
    return;
}

// One-shot blind transaction fingerprint backfill / verify (`--fingerprint-backfill [--dry-run]`, `--fingerprint-verify`, ADR 0023 P4 follow-up).
if (args.Contains(BlindFingerprintCommand.BackfillFlag) || args.Contains(BlindFingerprintCommand.VerifyFlag))
{
    Environment.ExitCode = await BlindFingerprintCommand.RunAsync(args);
    return;
}

// One-shot key lifecycle (`--key-rotate-kek`, `--key-rotate-dek <tenant>`, `--tenant-crypto-shred <tenant>`, ADR 0023 P6).
if (KeyLifecycleCommand.Handles(args))
{
    Environment.ExitCode = await KeyLifecycleCommand.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Operator setup wizard (#297): values the operator saved in /setup that the API applies (Apply=Api fields), below environment variables so the
// environment always wins. Read once now; reloaded after Build() for hosts that supply the connection string late (tests). Setup:IgnorePersisted=true skips it.
builder.Configuration.AddPersistedSetup(builder.Environment.EnvironmentName);

// Local override file (gitignored, optional): an appsettings.{env}.local.json escape hatch for secrets
// (e.g. Api:Key, Mx:WebhookSecret) that must never be committed.
builder.Configuration.AddJsonFile(
    $"appsettings.{builder.Environment.EnvironmentName}.local.json",
    optional: true,
    reloadOnChange: false);

builder.AddServiceDefaults();                                                         // OpenTelemetry, health checks, service discovery
builder.Services.AddOpenApi();
builder.Services.AddFlowLedgerTenancy(builder.Environment, builder.Configuration);
builder.Services.AddInfrastructure(builder.Configuration);                            // EF Core, Postgres, connectors, sync, stores
builder.Services.AddApplication();                                                    // handlers, validators
builder.Services.AddFlowLedgerQuartz();
builder.Services.AddFlowLedgerSetupReadiness();                                               // on-demand sync enqueued by verified webhooks

// Migrations are applied automatically only in Development (so `dotnet run` works), or when Database:MigrateOnStartup=true opts a
// host in (docker-compose sets it: it has no migration job). The data-environment guard is registered AFTER the migration service so
// the schema exists first; it refuses to start when the database marker and the MX config disagree across the production boundary.
if (builder.Environment.IsDevelopment() || builder.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    builder.Services.AddDatabaseMigrationService();
}

builder.Services.AddDataEnvironmentGuard();
builder.Services.AddHostedService<FlowLedger.Infrastructure.SimpleFin.SimpleFinMigration>();
builder.Services.AddFlowLedgerErrorHandling();                                        // ProblemDetails + central exception handlers
builder.Services.AddFlowLedgerAuthentication();
builder.Services.AddFlowLedgerRateLimiting(builder.Configuration);
builder.Services.AddFlowLedgerBilling(builder.Configuration);                                            // Billing:Mode=Disabled (default) = every feature on

// Opt-in forwarded headers (ForwardedHeaders:Enabled + KnownProxies/KnownNetworks): without it, behind a proxy the rate limiter and
// the loopback guard see the proxy address.
var trustForwardedHeaders = builder.AddFlowLedgerForwardedHeaders();

var app = builder.Build();
app.Configuration.RefreshPersistedSetup();

app.ValidateStartupSecrets();
app.UseFlowLedgerPipeline(trustForwardedHeaders);
app.MapFlowLedgerEndpoints();

app.Run();

// Make Program accessible to integration tests
public partial class Program { }
