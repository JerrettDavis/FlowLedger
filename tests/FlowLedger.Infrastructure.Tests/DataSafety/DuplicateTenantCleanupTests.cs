using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.DataSafety;

/// <summary>Issue #338 (c): the ADR 0014 mirror is found by content, and removal is gated by household refusal, detection, a typed token and a fresh verified backup.</summary>
public sealed class DuplicateTenantCleanupTests
{
    private static readonly Guid Household = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Mirror = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Other = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, int> Rows(int count, int offset = 0) =>
        Enumerable.Range(offset, count).ToDictionary(i => $"2026-01-{i % 28 + 1:00}|2026-01-01|{i}.00|USD|Debit|Manual", _ => 1);

    private static TenantProfile Profile(Guid id, int tx, bool household) =>
        new(id, "active", Now.AddDays(-30), household ? 1 : 0, household ? ["me@example.com"] : [], null, 1, tx, household);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeSource(IEnumerable<TenantProfile> profiles, Dictionary<Guid, IReadOnlyDictionary<string, int>> content) : IDuplicateTenantSource
    {
        public Dictionary<Guid, IReadOnlyDictionary<string, int>> Content { get; } = content;

        public Task<IReadOnlyList<TenantProfile>> ProfilesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantProfile>>([.. profiles]);

        public Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>> ContentAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>>(Content);
    }

    private sealed class FakeErasure(Guid household, FakeSource source) : ITenantErasure
    {
        public List<Guid> Erased { get; } = [];

        public string? RefusalFor(Guid tenantId) => tenantId == household ? "The household tenant cannot be erased." : null;

        public Task<TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default)
        {
            Erased.Add(tenantId);
            source.Content.Remove(tenantId);
            return Task.FromResult(new TenantErasureResult(tenantId, new Dictionary<string, int> { ["transactions"] = 735 }, 0, Now));
        }
    }

    private sealed class FakeBackups(BackupRunResult? latest) : IBackupEvidence
    {
        public int Runs { get; private set; }

        public Task<BackupRunResult?> LatestAsync(CancellationToken ct) => Task.FromResult(latest);

        public Task<BackupRunResult> RunAsync(CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(Backup(Now, true, true));
        }
    }

    private static BackupRunResult Backup(DateTimeOffset finished, bool ok, bool? drill) =>
        new(ok, finished.AddMinutes(-2), finished, "/backups/x", 1000, null, null, drill, ok ? null : "failed");

    private static (DuplicateTenantCleanup Cleanup, FakeErasure Erasure, FakeSource Source, FakeBackups Backups) Build(BackupRunResult? backup, bool mirrorIsSubset = true)
    {
        var content = new Dictionary<Guid, IReadOnlyDictionary<string, int>>
        {
            [Household] = Rows(1000),
            [Mirror] = mirrorIsSubset ? Rows(735) : Rows(735, 5000),
            [Other] = Rows(50, 9000),
        };
        var source = new FakeSource([Profile(Household, 1000, true), Profile(Mirror, 735, false), Profile(Other, 50, false)], content);
        var erasure = new FakeErasure(Household, source);
        var backups = new FakeBackups(backup);
        var clock = new FixedClock(Now);
        return (new DuplicateTenantCleanup(source, erasure, backups, clock), erasure, source, backups);
    }

    [Fact]
    public async Task Detects_the_tenant_whose_content_mirrors_the_household_and_recommends_it()
    {
        var (cleanup, _, _, _) = Build(null);

        var report = await cleanup.DetectAsync(default);

        report.Pairs.Should().ContainSingle().Which.Matched.Should().Be(735);
        report.Candidates.Should().BeEquivalentTo([Household, Mirror]);
        report.Recommended.Should().Be(Mirror);
    }

    [Fact]
    public async Task Unrelated_tenants_are_not_a_mirror_and_nothing_is_recommended()
    {
        var (cleanup, _, _, _) = Build(null, mirrorIsSubset: false);

        var report = await cleanup.DetectAsync(default);

        report.Pairs.Should().BeEmpty();
        report.Recommended.Should().BeNull();
    }

    [Fact]
    public async Task Without_the_token_removal_is_only_a_preview_that_names_the_token()
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));

        var outcome = await cleanup.RemoveAsync(Mirror, null, DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        outcome.Executed.Should().BeFalse();
        outcome.ConfirmationToken.Should().Be(DuplicateTenantCleanup.ConfirmationTokenFor(Mirror));
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wrong_token_removes_nothing()
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));

        var outcome = await cleanup.RemoveAsync(Mirror, DuplicateTenantCleanup.ConfirmationTokenFor(Other), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        outcome.Executed.Should().BeFalse();
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task The_household_tenant_is_refused_even_with_its_token()
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));

        var act = () => cleanup.RemoveAsync(Household, DuplicateTenantCleanup.ConfirmationTokenFor(Household), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        await act.Should().ThrowAsync<DuplicateCleanupRefusedException>();
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tenant_outside_any_mirrored_pair_is_refused()
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));

        var act = () => cleanup.RemoveAsync(Other, DuplicateTenantCleanup.ConfirmationTokenFor(Other), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        await act.Should().ThrowAsync<DuplicateCleanupRefusedException>();
        erasure.Erased.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true, 5)]
    [InlineData(true, false, 5)]
    [InlineData(true, null, 5)]
    [InlineData(true, true, 120)]
    public async Task A_missing_failed_undrilled_or_stale_backup_blocks_removal(bool ok, bool? drill, int ageMinutes)
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-ageMinutes), ok, drill));

        var act = () => cleanup.RemoveAsync(Mirror, DuplicateTenantCleanup.ConfirmationTokenFor(Mirror), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        await act.Should().ThrowAsync<DuplicateCleanupRefusedException>();
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task No_backup_at_all_blocks_removal()
    {
        var (cleanup, erasure, _, _) = Build(null);

        var act = () => cleanup.RemoveAsync(Mirror, DuplicateTenantCleanup.ConfirmationTokenFor(Mirror), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        await act.Should().ThrowAsync<DuplicateCleanupRefusedException>();
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task With_the_token_and_a_fresh_verified_backup_the_mirror_is_erased_and_nothing_remains()
    {
        var (cleanup, erasure, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));

        var outcome = await cleanup.RemoveAsync(Mirror, DuplicateTenantCleanup.ConfirmationTokenFor(Mirror), DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        outcome.Executed.Should().BeTrue();
        outcome.Erasure!.TotalRows.Should().Be(735);
        outcome.TransactionsRemaining.Should().Be(0);
        erasure.Erased.Should().Equal(Mirror);
    }

    [Fact]
    public async Task Snapshot_delegates_to_the_verified_backup_runner()
    {
        var (cleanup, _, _, backups) = Build(null);

        var run = await cleanup.SnapshotAsync(default);

        run.Ok.Should().BeTrue();
        backups.Runs.Should().Be(1);
    }

    [Fact]
    public async Task A_second_removal_after_the_erase_is_refused_because_the_pair_is_gone()
    {
        var (cleanup, _, _, _) = Build(Backup(Now.AddMinutes(-5), true, true));
        var token = DuplicateTenantCleanup.ConfirmationTokenFor(Mirror);
        await cleanup.RemoveAsync(Mirror, token, DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        var again = () => cleanup.RemoveAsync(Mirror, token, DuplicateTenantCleanup.DefaultMaxBackupAge, default);

        await again.Should().ThrowAsync<DuplicateCleanupRefusedException>("the command is safe to re-run");
    }
}
