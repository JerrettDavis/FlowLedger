using FlowLedger.Infrastructure.DataSafety;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Api.Tests;

/// <summary>Issue #338 (b): preflight gates apply, stages run in order with a verify each, a failure stops the run, and the rollback artifact exists before the first change.</summary>
public sealed class RolloutOrchestratorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rollout-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeRunner(Func<string[], int>? exit = null) : IStageRunner
    {
        public List<string> Calls { get; } = [];

        public string? ArtifactSeenAtFirstApply { get; set; }

        public string? Dir { get; set; }

        public Task<int> RunAsync(string[] args, CancellationToken ct)
        {
            Calls.Add(string.Join(' ', args));
            if (ArtifactSeenAtFirstApply is null && !args.Contains("--dry-run") && Dir is not null && Directory.Exists(Dir))
            {
                ArtifactSeenAtFirstApply = string.Join(',', Directory.GetFiles(Dir).Select(Path.GetExtension));
            }

            return Task.FromResult(exit?.Invoke(args) ?? 0);
        }
    }

    private sealed class FakeBackups(BackupRunResult? latest, BackupRunResult? snapshot = null) : IBackupEvidence
    {
        public int Snapshots { get; private set; }

        public Task<BackupRunResult?> LatestAsync(CancellationToken ct) => Task.FromResult(latest);

        public Task<BackupRunResult> RunAsync(CancellationToken ct)
        {
            Snapshots++;
            return Task.FromResult(snapshot ?? Backup(Now, true, true));
        }
    }

    private sealed class FakeSink : IRolloutStatusSink
    {
        public List<(string Status, string Detail)> Recorded { get; } = [];

        public Task RecordAsync(string status, string detail, CancellationToken ct)
        {
            Recorded.Add((status, detail));
            return Task.CompletedTask;
        }
    }

    private static BackupRunResult Backup(DateTimeOffset finished, bool ok, bool? drill) =>
        new(ok, finished.AddMinutes(-2), finished, "/backups/snap", 10, null, null, drill, ok ? null : "boom");

    private static List<RolloutStage> Stages() =>
    [
        new("migrate", "Migrations", null, ["--migrate"], ["--migrate"], "restore"),
        new("directory", "Directory", ["--directory-populate", "--dry-run"], ["--directory-populate"], ["--directory-populate", "--dry-run"], "flag off"),
        new("column-encryption", "Columns", ["--column-encryption-backfill", "--dry-run"], ["--column-encryption-backfill"], ["--column-encryption-verify", "--require-complete"], "decrypt-all"),
    ];

    private RolloutOptions Options(bool apply, bool snapshot = false) => new(apply, snapshot, TimeSpan.FromMinutes(60), _dir);

    private (RolloutOrchestrator Orchestrator, FakeRunner Runner, FakeBackups Backups, FakeSink Sink) Build(BackupRunResult? latest, Func<string[], int>? exit = null, BackupRunResult? snapshot = null)
    {
        var runner = new FakeRunner(exit) { Dir = _dir };
        var backups = new FakeBackups(latest, snapshot);
        var sink = new FakeSink();
        return (new RolloutOrchestrator(Stages(), runner, backups, sink, new FixedClock(Now)), runner, backups, sink);
    }

    [Fact]
    public async Task Without_apply_it_plans_with_dry_runs_only_and_changes_nothing()
    {
        var (o, runner, _, sink) = Build(Backup(Now.AddMinutes(-10), true, true));

        var run = await o.RunAsync(Options(false), default);

        run.Status.Should().Be("planned");
        runner.Calls.Should().Equal("--directory-populate --dry-run", "--column-encryption-backfill --dry-run");
        Directory.Exists(_dir).Should().BeFalse("no artifact is written until something would change");
        sink.Recorded.Should().ContainSingle().Which.Status.Should().Be("planned");
    }

    [Theory]
    [InlineData(false, true, 5)]
    [InlineData(true, false, 5)]
    [InlineData(true, null, 5)]
    [InlineData(true, true, 200)]
    public async Task A_failed_undrilled_or_stale_backup_blocks_everything(bool ok, bool? drill, int ageMinutes)
    {
        var (o, runner, _, sink) = Build(Backup(Now.AddMinutes(-ageMinutes), ok, drill));

        var run = await o.RunAsync(Options(true), default);

        run.Status.Should().Be("blocked");
        runner.Calls.Should().BeEmpty();
        sink.Recorded.Single().Status.Should().Be("blocked");
    }

    [Fact]
    public async Task No_backup_blocks_and_the_snapshot_flag_takes_one_first()
    {
        var (blocked, runner1, _, _) = Build(null);
        (await blocked.RunAsync(Options(true), default)).Status.Should().Be("blocked");
        runner1.Calls.Should().BeEmpty();

        var (o, runner, backups, _) = Build(Backup(Now, true, true));
        var run = await o.RunAsync(Options(true, snapshot: true), default);

        backups.Snapshots.Should().Be(1);
        run.Status.Should().Be("ok");
        runner.Calls.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_failing_snapshot_blocks()
    {
        var (o, runner, _, _) = Build(Backup(Now, true, true), snapshot: Backup(Now, true, false));

        var run = await o.RunAsync(Options(true, snapshot: true), default);

        run.Status.Should().Be("blocked");
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_dry_run_blocks_before_any_apply()
    {
        var (o, runner, _, _) = Build(Backup(Now.AddMinutes(-1), true, true), a => a.Contains("--column-encryption-backfill") ? 3 : 0);

        var run = await o.RunAsync(Options(true), default);

        run.Status.Should().Be("blocked");
        runner.Calls.Should().NotContain("--migrate");
    }

    [Fact]
    public async Task Apply_runs_every_stage_then_its_verify_in_order_and_records_ok()
    {
        var (o, runner, _, sink) = Build(Backup(Now.AddMinutes(-1), true, true));

        var run = await o.RunAsync(Options(true), default);

        run.Status.Should().Be("ok");
        runner.Calls.Should().Equal(
            "--directory-populate --dry-run",
            "--column-encryption-backfill --dry-run",
            "--migrate",
            "--migrate",
            "--directory-populate",
            "--directory-populate --dry-run",
            "--column-encryption-backfill",
            "--column-encryption-verify --require-complete");
        sink.Recorded.Single().Status.Should().Be("ok");
        File.Exists(run.ArtifactPath).Should().BeTrue();
    }

    [Fact]
    public async Task The_rollback_artifact_exists_before_the_first_apply_and_names_the_snapshot_and_each_undo()
    {
        var (o, runner, _, _) = Build(Backup(Now.AddMinutes(-1), true, true));

        var run = await o.RunAsync(Options(true), default);

        runner.ArtifactSeenAtFirstApply.Should().Contain(".json").And.Contain(".md");
        var md = File.ReadAllText(Path.ChangeExtension(run.ArtifactPath!, ".md"));
        md.Should().Contain("/backups/snap").And.Contain("decrypt-all").And.Contain("restore");
        md.IndexOf("decrypt-all", StringComparison.Ordinal).Should().BeLessThan(md.IndexOf("flag off", StringComparison.Ordinal), "undo runs in reverse stage order");
    }

    [Fact]
    public async Task A_failed_apply_stops_the_run_and_later_stages_never_start()
    {
        var (o, runner, _, sink) = Build(Backup(Now.AddMinutes(-1), true, true), a => a.Length == 1 && a[0] == "--directory-populate" ? 1 : 0);

        var run = await o.RunAsync(Options(true), default);

        run.Status.Should().Be("failed");
        runner.Calls.Should().NotContain("--column-encryption-backfill");
        sink.Recorded.Single().Detail.Should().Contain("directory apply");
        File.ReadAllText(run.ArtifactPath!).Should().Contain("\"failed\"");
    }

    [Fact]
    public void Stages_follow_the_flags_that_are_on()
    {
        static IConfiguration Config(params (string, string)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(k => k.Item1, k => (string?)k.Item2)).Build();

        RolloutCommand.Stages(Config()).Select(s => s.Id).Should().Equal("migrate");
        RolloutCommand.Stages(Config(("TenantProtection:Directory", "true"), ("TenantProtection:ColumnEncryption", "true"), ("TenantProtection:BlindFingerprintRead", "true")))
            .Select(s => s.Id).Should().Equal("migrate", "directory", "column-encryption", "fingerprint");
    }
}
