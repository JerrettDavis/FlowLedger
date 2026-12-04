using System.Globalization;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Setup;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// Issue #338 (b) one-command production rollout (no web server): <c>--rollout [--apply] [--snapshot] [--artifact-dir D] [--max-backup-age-minutes N]</c>.
/// Without <c>--apply</c> it is a plan: preflight (a verified, restore-drilled backup from the last hour) and a dry run of every stage whose flag is on; nothing changes.
/// With <c>--apply</c> it runs, in order, <c>--migrate</c>, <c>--directory-populate</c> (when <c>TenantProtection:Directory</c> is on), <c>--column-encryption-backfill</c>
/// (<c>ColumnEncryption</c>) and <c>--fingerprint-backfill</c> (<c>BlindFingerprint</c> or <c>BlindFingerprintRead</c>), each followed by its verify, stops at the first
/// failure, and writes a rollback artifact before the first change. Re-run to resume. The outcome shows in the setup wizard's Data rollout step.
/// Exit codes: 0 ok or planned, 1 a stage failed, 3 preflight blocked (nothing changed). Prod is a user action: nothing here runs by itself and it never edits configuration.
/// </summary>
internal static class RolloutCommand
{
    public const string Flag = "--rollout";

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            await using var scope = host.Services.CreateAsyncScope();
            var backups = scope.ServiceProvider.GetService<IBackupEvidence>();
            if (backups is null)
            {
                Console.Error.WriteLine("The ledger connection is not configured (ConnectionStrings:flowledger).");
                return 3;
            }

            var recorder = host.Services.GetService<RolloutStatusRecorder>();
            var options = new RolloutOptions(
                args.Contains("--apply"),
                args.Contains("--snapshot"),
                int.TryParse(ValueOf(args, "--max-backup-age-minutes"), CultureInfo.InvariantCulture, out var m) && m > 0 ? TimeSpan.FromMinutes(m) : DuplicateTenantCleanup.DefaultMaxBackupAge,
                ValueOf(args, "--artifact-dir") ?? Path.Combine(Environment.CurrentDirectory, "rollout-artifacts"));
            var orchestrator = new RolloutOrchestrator(Stages(builder.Configuration), new InProcessStageRunner(), backups, new WizardSink(recorder), TimeProvider.System);
            var run = await orchestrator.RunAsync(options, CancellationToken.None);

            Console.WriteLine($"Rollout {run.Status}: {run.Detail}");
            foreach (var r in run.Results)
            {
                Console.WriteLine($"  {r.Stage} {r.Phase}: exit {r.ExitCode}");
            }

            if (run.ArtifactPath is not null)
            {
                Console.WriteLine($"Rollback artifact: {run.ArtifactPath} (and the .md checklist beside it)");
            }

            if (run.Status == "planned")
            {
                Console.WriteLine("Preflight is clean and every dry run passed. Nothing was changed. Run again with --apply.");
            }

            return run.Status switch { "ok" or "planned" => 0, "blocked" => 3, _ => 1 };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Rollout failed: {ex.Message}");
            return 1;
        }
#pragma warning restore RS0030
    }

    /// <summary>The stages in runbook order, limited to those whose protection flag is on in this configuration.</summary>
    internal static IReadOnlyList<RolloutStage> Stages(IConfiguration configuration)
    {
        var stages = new List<RolloutStage>
        {
            new("migrate", "Schema migrations", null, [MigrateCommand.Flag], [MigrateCommand.Flag],
                "Migrations are forward-only: restore the snapshot above and start the previous release image. Do not edit __EFMigrationsHistory."),
        };
        if (configuration.GetValue<bool>("TenantProtection:Directory"))
        {
            stages.Add(new("directory", "Tenant directory population",
                [DirectoryPopulateCommand.Flag, "--dry-run"], [DirectoryPopulateCommand.Flag], [DirectoryPopulateCommand.Flag, "--dry-run"],
                "Only before any data key exists: set TenantProtection:Directory=false and restart. The ledger was never changed."));
        }

        if (configuration.GetValue<bool>("TenantProtection:ColumnEncryption"))
        {
            stages.Add(new("column-encryption", "Column encryption backfill",
                [ColumnEncryptionCommand.BackfillFlag, "--dry-run"], [ColumnEncryptionCommand.BackfillFlag], [ColumnEncryptionCommand.VerifyFlag, "--require-complete"],
                "ColumnEncryptionAllowLegacyPlaintext=true, then ColumnEncryptionWrite=false on every host, then --column-encryption-decrypt-all until it exits 0, then --column-encryption-verify --require-decrypted."));
        }

        if (configuration.GetValue<bool>("TenantProtection:BlindFingerprint") || configuration.GetValue<bool>("TenantProtection:BlindFingerprintRead"))
        {
            stages.Add(new("fingerprint", "Blind fingerprint backfill",
                [BlindFingerprintCommand.BackfillFlag, "--dry-run"], [BlindFingerprintCommand.BackfillFlag], [BlindFingerprintCommand.VerifyFlag, "--require-complete"],
                "There is no in-place undo of a blind fingerprint: restore the ledger and directory dumps taken before this stage (runbook Stage 3)."));
        }

        return stages;
    }

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>Runs the real one-shot command in this process, exactly as the operator would from the shell.</summary>
    private sealed class InProcessStageRunner : IStageRunner
    {
        public Task<int> RunAsync(string[] args, CancellationToken ct) => args[0] switch
        {
            MigrateCommand.Flag => MigrateCommand.RunAsync(args),
            DirectoryPopulateCommand.Flag => DirectoryPopulateCommand.RunAsync(args),
            ColumnEncryptionCommand.BackfillFlag or ColumnEncryptionCommand.VerifyFlag => ColumnEncryptionCommand.RunAsync(args),
            BlindFingerprintCommand.BackfillFlag or BlindFingerprintCommand.VerifyFlag => BlindFingerprintCommand.RunAsync(args),
            _ => throw new InvalidOperationException($"Unknown rollout stage command '{args[0]}'."),
        };
    }

    /// <summary>The wizard status is a courtesy: when it cannot be written (before the first migration the tables may not exist) the run's result still stands.</summary>
    private sealed class WizardSink(RolloutStatusRecorder? recorder) : IRolloutStatusSink
    {
        public async Task RecordAsync(string status, string detail, CancellationToken ct)
        {
            if (recorder is null)
            {
                return;
            }

            try
            {
                await recorder.RecordAsync(status, detail, ct);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Note: the setup wizard status could not be recorded ({ex.GetType().Name}).");
            }
        }
    }
}
