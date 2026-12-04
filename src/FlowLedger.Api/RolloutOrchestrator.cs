using System.Globalization;
using System.Text;
using System.Text.Json;
using FlowLedger.Infrastructure.DataSafety;

namespace FlowLedger.Api;

/// <summary>One step of the rollout. Commands are the existing one-shot commands, run as they would be by hand.</summary>
/// <param name="DryRun">Arguments of the dry run, or null when the command has none.</param>
/// <param name="Rollback">What an operator does to undo this stage (written into the rollback artifact).</param>
internal sealed record RolloutStage(string Id, string Title, string[]? DryRun, string[] Apply, string[] Verify, string Rollback);

/// <summary>Runs one existing command (the real one calls its <c>RunAsync</c>; tests fake it) and returns its exit code.</summary>
internal interface IStageRunner
{
    Task<int> RunAsync(string[] args, CancellationToken ct);
}

/// <summary>Where the outcome is recorded for the setup wizard (the real one writes setup flags).</summary>
internal interface IRolloutStatusSink
{
    Task RecordAsync(string status, string detail, CancellationToken ct);
}

internal sealed record RolloutOptions(bool Apply, bool Snapshot, TimeSpan MaxBackupAge, string ArtifactDir);

internal sealed record StageResult(string Stage, string Phase, int ExitCode, DateTimeOffset AtUtc);

/// <summary>The outcome of one orchestrated run. <see cref="Status"/> is <c>ok</c>, <c>planned</c> (preflight clean, nothing applied), <c>blocked</c> (nothing changed) or <c>failed</c>.</summary>
internal sealed record RolloutRun(string Status, IReadOnlyList<string> Blockers, IReadOnlyList<StageResult> Results, string? SnapshotDir, DateTimeOffset? BackupFinishedUtc, string? ArtifactPath)
{
    public string Detail => Status switch
    {
        "blocked" => string.Join("; ", Blockers),
        "failed" => Results.LastOrDefault(r => r.ExitCode != 0) is { } f ? $"failed at {f.Stage} {f.Phase} (exit {f.ExitCode})" : "a stage failed",
        _ => Results.Where(r => r.Phase == "verify").Select(r => r.Stage).ToList() is { Count: > 0 } done ? "verified: " + string.Join(", ", done) : "no stage has changed data",
    };
}

/// <summary>
/// Issue #338 (b): one orchestrated production rollout. Preflight (a verified, restore-drilled backup newer than the limit, and a clean dry run of every enabled stage)
/// gates apply; apply runs each stage then its verify and stops at the first failure; a rollback artifact (JSON and a Markdown checklist naming the snapshot to restore
/// and the exact undo commands) is written BEFORE the first change and refreshed after every stage; the outcome is recorded for the wizard. Every command it runs is
/// already idempotent, so re-running after a failure resumes. It never edits configuration: stages whose flag is off are not part of the plan.
/// </summary>
internal sealed class RolloutOrchestrator(IReadOnlyList<RolloutStage> stages, IStageRunner runner, IBackupEvidence backups, IRolloutStatusSink sink, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public async Task<RolloutRun> RunAsync(RolloutOptions options, CancellationToken ct)
    {
        var results = new List<StageResult>();
        var blockers = new List<string>();
        BackupRunResult? backup = null;

        if (options.Apply && options.Snapshot)
        {
            var taken = await backups.RunAsync(ct);
            if (!taken.Ok || taken.DrillOk != true)
            {
                blockers.Add($"The snapshot did not verify (ok={taken.Ok}, drill={taken.DrillOk}): {taken.Error}");
            }
        }

        if (blockers.Count == 0)
        {
            backup = await backups.LatestAsync(ct);
            if (backup is not { Ok: true, DrillOk: true })
            {
                blockers.Add("No verified backup (snapshot plus passing restore drill) exists. Take one: --rollout --apply --snapshot, or POST /api/data/backup-now.");
            }
            else if (clock.GetUtcNow() - backup.FinishedUtc > options.MaxBackupAge)
            {
                blockers.Add($"The newest verified backup finished {(clock.GetUtcNow() - backup.FinishedUtc).TotalMinutes:0} minutes ago (limit {options.MaxBackupAge.TotalMinutes:0}). Take a fresh one.");
            }
        }

        if (blockers.Count == 0)
        {
            foreach (var stage in stages.Where(s => s.DryRun is not null))
            {
                var code = await runner.RunAsync(stage.DryRun!, ct);
                results.Add(new StageResult(stage.Id, "dry-run", code, clock.GetUtcNow()));
                if (code != 0)
                {
                    blockers.Add($"Dry run of '{stage.Id}' exited {code}.");
                }
            }
        }

        if (blockers.Count > 0)
        {
            return await FinishAsync("blocked", blockers, results, backup, null, ct);
        }

        if (!options.Apply)
        {
            return await FinishAsync("planned", [], results, backup, null, ct);
        }

        var artifact = Path.Combine(options.ArtifactDir, $"rollout-{clock.GetUtcNow():yyyyMMddTHHmmssZ}");
        WriteArtifact(artifact, "in-progress", results, backup);
        foreach (var stage in stages)
        {
            foreach (var (phase, args) in new[] { ("apply", stage.Apply), ("verify", stage.Verify) })
            {
                var code = await runner.RunAsync(args, ct);
                results.Add(new StageResult(stage.Id, phase, code, clock.GetUtcNow()));
                WriteArtifact(artifact, code == 0 ? "in-progress" : "failed", results, backup);
                if (code != 0)
                {
                    return await FinishAsync("failed", [], results, backup, artifact, ct);
                }
            }
        }

        WriteArtifact(artifact, "ok", results, backup);
        return await FinishAsync("ok", [], results, backup, artifact, ct);
    }

    private async Task<RolloutRun> FinishAsync(string status, IReadOnlyList<string> blockers, List<StageResult> results, BackupRunResult? backup, string? artifact, CancellationToken ct)
    {
        var run = new RolloutRun(status, blockers, results, backup?.SnapshotDir, backup?.FinishedUtc, artifact is null ? null : artifact + ".json");
        await sink.RecordAsync(status, $"{run.Detail} ({clock.GetUtcNow():u})", ct);
        return run;
    }

    private void WriteArtifact(string basePath, string status, IReadOnlyList<StageResult> results, BackupRunResult? backup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(basePath))!);
        var doc = new
        {
            status,
            writtenUtc = clock.GetUtcNow(),
            snapshotDir = backup?.SnapshotDir,
            backupFinishedUtc = backup?.FinishedUtc,
            stages = stages.Select(s => new { s.Id, s.Title, apply = s.Apply, verify = s.Verify, rollback = s.Rollback }),
            results,
        };
        File.WriteAllText(basePath + ".json", JsonSerializer.Serialize(doc, Json));

        var md = new StringBuilder();
        md.AppendLine("# Rollout rollback checklist").AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"Run status: {status}. Written {clock.GetUtcNow():u}.").AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"Snapshot taken before the first change: {backup?.SnapshotDir ?? "(none recorded)"} (finished {backup?.FinishedUtc:u}). Keep it until you are certain.").AppendLine();
        md.AppendLine("Undo in reverse order of the stages that ran:").AppendLine();
        foreach (var stage in stages.Reverse())
        {
            var ran = results.Any(r => r.Stage == stage.Id && r.Phase == "apply");
            md.AppendLine(CultureInfo.InvariantCulture, $"- {stage.Title}{(ran ? string.Empty : " (not run yet)")}: {stage.Rollback}");
        }

        md.AppendLine().AppendLine("Full restore: stop the stack, restore the snapshot above (docs/self-hosting/backups-and-recovery.md), start the previous release image. Row-level security: scripts/rehearsal/rls-rollback.sql.");
        File.WriteAllText(basePath + ".md", md.ToString());
    }
}
