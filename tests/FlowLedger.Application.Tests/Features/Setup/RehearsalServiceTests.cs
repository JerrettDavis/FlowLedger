using System.Text.Json;
using FlowLedger.Application.Features.Setup;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>
/// The pre-flight rehearsals hub (#338): stage order and gating, the escrow proof never keeping or returning pasted key material, the duplicate-tenant flow
/// (detect, snapshot, typed confirmation, removal gated on escrow), and the Stripe and email stages derived from their own steps. All ports are fakes.
/// </summary>
public sealed class RehearsalServiceTests
{
    private const string PastedKek = "PASTED-KEK-base64-FAKE-aaaaaaaaaaaaaaaaaaaaaaaa=";
    private const string PastedDirectoryKey = "PASTED-DIRECTORY-KEY-FAKE-bbbbbbbbbbbbbbbbbbbb=";
    private const string ConfiguredDirectoryKey = "CONFIGURED-DIRECTORY-KEY-FAKE-cccccccccccccc=";

    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public Dictionary<string, SetupStepState> States { get; } = [];

        public bool CanStoreSecrets => true;

        public Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStepState>>([.. States.Values]);

        public Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStoredValue>>([.. Values.Values]);

        public Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct)
        {
            foreach (var w in writes)
            {
                if (w.Value is null)
                {
                    Values.Remove(w.ConfigKey);
                }
                else
                {
                    Values[w.ConfigKey] = new SetupStoredValue(w.ConfigKey, stepId, w.Value, w.IsSecret, now);
                }
            }

            States[stepId] = new SetupStepState(stepId, SetupStepStatus.InProgress, null, null, now);
            return Task.CompletedTask;
        }

        public Task SetStateAsync(SetupStepState state, CancellationToken ct)
        {
            States[state.StepId] = state;
            return Task.CompletedTask;
        }

        public void Flag(string stage, string name, string value) =>
            Values[SetupRegistry.RehearsalFlag(stage, name)] = new SetupStoredValue(SetupRegistry.RehearsalFlag(stage, name), SetupRegistry.Rehearsal, value, false, TestClock.Instant);

        public void Step(string id, SetupStepStatus status, string? error = null) =>
            States[id] = new SetupStepState(id, status, status == SetupStepStatus.Verified ? TestClock.Instant : null, error, TestClock.Instant);
    }

    private sealed class Host : ISetupHost
    {
        public Dictionary<string, string> Config { get; } = [];

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => Config.GetValueOrDefault(configKey);
    }

    private sealed class FakeEscrow : IEscrowRehearsal
    {
        public bool Available { get; set; } = true;

        public string? CurrentKekId { get; set; } = "kek-current";

        public string? DirectoryKeyId { get; set; }

        public string Outcome { get; set; } = "proven";

        public List<string> Seen { get; } = [];

        public bool Throw { get; set; }

        public Task<EscrowProof> ProveAsync(string pastedKek, CancellationToken ct)
        {
            Seen.Add(pastedKek);
            if (Throw)
            {
                throw new InvalidOperationException("boom " + pastedKek);
            }

            return Task.FromResult(new EscrowProof(Outcome, Outcome == "proven" ? "KEK: proven (id kek-current)." : "KEK: not the running key.", "kek-current", CurrentKekId, 3, Outcome == "proven" ? 3 : 0, 0, 0));
        }
    }

    private sealed class FakeDuplicates : IDuplicateTenantRehearsal
    {
        public static readonly Guid Household = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid Mirror = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public int MirrorRows { get; set; } = 735;

        public bool HasPair { get; set; } = true;

        public BackupFacts? Backup { get; set; }

        public string? Refuse { get; set; }

        public List<(Guid Tenant, string Token)> Removals { get; } = [];

        public Task<DuplicateDetection> DetectAsync(CancellationToken ct) => Task.FromResult(new DuplicateDetection(
            [
                new DuplicateTenantInfo(Household, "active", TestClock.Instant.AddDays(-90), 1, ["owner@example.test"], TestClock.Instant, 3, 800, true),
                new DuplicateTenantInfo(Mirror, "active", TestClock.Instant.AddDays(-30), 1, ["twin@example.test"], null, 3, MirrorRows, false),
            ],
            HasPair ? [new DuplicatePairInfo(Household, Mirror, 800, MirrorRows, MirrorRows, 1.0)] : [],
            HasPair ? Mirror : null,
            HasPair ? "mirrors" : "none"));

        public Task<BackupFacts?> LatestBackupAsync(CancellationToken ct) => Task.FromResult(Backup);

        public Task<BackupFacts> SnapshotAsync(CancellationToken ct) => Task.FromResult(Backup = new BackupFacts(TestClock.Instant, true, true, null));

        public string ConfirmationTokenFor(Guid tenantId) => "remove-" + tenantId.ToString("N")[..12];

        public Task<DuplicateRemoval> RemoveAsync(Guid tenantId, string confirmation, CancellationToken ct)
        {
            if (Refuse is not null)
            {
                throw new RehearsalRefusedException(Refuse);
            }

            Removals.Add((tenantId, confirmation));
            return Task.FromResult(new DuplicateRemoval(true, 735, 2, 0));
        }
    }

    private readonly MemoryStore _store = new();
    private readonly Host _host = new();
    private readonly FakeEscrow _escrow = new();
    private readonly FakeDuplicates _dupes = new();

    private RehearsalService Service(bool withEscrow = true, bool withDuplicates = true) =>
        new(_store, TestClock.Provider, NullLogger<RehearsalService>.Instance, withEscrow ? _escrow : null, withDuplicates ? _dupes : null);

    private static RehearsalStageView Stage(RehearsalOverview overview, string id) => overview.Stages.Single(s => s.Id == id);

    [Fact]
    public void The_step_is_optional_in_the_go_live_group_and_needs_the_keys_step()
    {
        var step = SetupRegistry.Find(SetupRegistry.Rehearsal)!;

        step.Optional.Should().BeTrue("a rehearsal hub never gates go-live");
        step.Group.Should().Be("Go live");
        step.Requires.Should().Equal(SetupRegistry.Keys);
        step.Kind.Should().Be(SetupStepKind.Rehearsal);
        step.VerifierId.Should().Be(SetupRegistry.Rehearsal);
    }

    [Fact]
    public async Task The_four_stages_come_in_dependency_order_and_start_not_run()
    {
        var overview = await Service().GetOverviewAsync(default);

        overview.Stages.Select(s => s.Id).Should().Equal("escrow", "duplicates", "stripe", "smtp");
        overview.Stages.Select(s => s.Order).Should().Equal(1, 2, 3, 4);
        overview.Stages.Should().OnlyContain(s => s.State == RehearsalState.NotRun);
        overview.PassedCount.Should().Be(0);
    }

    [Fact]
    public async Task Escrow_without_a_key_lifecycle_stays_not_run_and_cannot_be_proved()
    {
        _escrow.Available = false;
        var service = Service();

        (await service.GetOverviewAsync(default)).Stages[0].State.Should().Be(RehearsalState.NotRun);
        var result = await service.ProveEscrowAsync(PastedKek, null, default);

        result.Status.Should().Be(409);
        _escrow.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_proven_escrow_is_recorded_without_the_pasted_key_anywhere()
    {
        _escrow.DirectoryKeyId = SetupKeys.KeyId(ConfiguredDirectoryKey);
        var service = Service();

        var result = await service.ProveEscrowAsync(PastedKek, ConfiguredDirectoryKey, default);

        result.Ok.Should().BeTrue();
        result.Value!.Proven.Should().BeTrue();
        Stage(result.Value.Overview, "escrow").State.Should().Be(RehearsalState.Passed);
        _store.Values.Keys.Should().OnlyContain(k => k.StartsWith(SetupRegistry.FlagPrefix + "rehearsal:escrow:", StringComparison.Ordinal));
        _store.Values.Values.Should().OnlyContain(v => !v.IsSecret);
        var everything = string.Join('\n', _store.Values.Values.Select(v => v.Value)) + JsonSerializer.Serialize(result.Value);
        everything.Should().NotContain(PastedKek).And.NotContain(ConfiguredDirectoryKey);
        _store.Values[SetupRegistry.RehearsalFlag("escrow", "kek-id")].Value.Should().Be("kek-current");
        _store.Values.Should().ContainKey(SetupRegistry.RehearsalFlag("escrow", "directory-id"));
    }

    [Fact]
    public async Task A_wrong_directory_key_fails_the_stage_even_when_the_kek_proves()
    {
        _escrow.DirectoryKeyId = SetupKeys.KeyId(ConfiguredDirectoryKey);
        var service = Service();

        var result = await service.ProveEscrowAsync(PastedKek, PastedDirectoryKey, default);

        result.Value!.Proven.Should().BeFalse();
        Stage(result.Value.Overview, "escrow").State.Should().Be(RehearsalState.Failed);
        JsonSerializer.Serialize(result.Value).Should().NotContain(PastedDirectoryKey).And.NotContain(ConfiguredDirectoryKey);
    }

    [Fact]
    public async Task A_kek_that_is_not_the_running_key_is_recorded_as_failed()
    {
        _escrow.Outcome = "not-proven";

        var result = await Service().ProveEscrowAsync(PastedKek, null, default);

        result.Ok.Should().BeTrue("a failed proof is an answer, not an error");
        result.Value!.Proven.Should().BeFalse();
        Stage(result.Value.Overview, "escrow").State.Should().Be(RehearsalState.Failed);
    }

    [Fact]
    public async Task A_check_that_throws_never_leaks_the_pasted_key_into_the_answer()
    {
        _escrow.Throw = true;

        var result = await Service().ProveEscrowAsync(PastedKek, null, default);

        result.Status.Should().Be(500);
        (result.Title + result.Detail).Should().NotContain(PastedKek);
        _store.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task A_proof_of_a_key_that_has_since_been_rotated_no_longer_counts()
    {
        var service = Service();
        await service.ProveEscrowAsync(PastedKek, null, default);
        _escrow.CurrentKekId = "kek-rotated";

        var stage = Stage(await service.GetOverviewAsync(default), "escrow");

        stage.State.Should().Be(RehearsalState.Failed);
        stage.Detail.Should().Contain("changed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_kek_is_refused_before_anything_runs(string kek)
    {
        var result = await Service().ProveEscrowAsync(kek, null, default);

        result.Status.Should().Be(400);
        _escrow.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task Escrow_notes_say_which_other_keys_are_confirmed_and_mention_the_data_admin_key()
    {
        _store.Values[SetupRegistry.KeyBackupFlag("secrets-key")] = new SetupStoredValue(SetupRegistry.KeyBackupFlag("secrets-key"), "keys", "true", false, TestClock.Instant);

        var notes = Stage(await Service().GetOverviewAsync(default), "escrow").Notes;

        notes.Should().Contain(n => n.StartsWith("Secrets:EncryptionKey: escrow confirmed", StringComparison.Ordinal));
        notes.Should().Contain(n => n.StartsWith("Api:TenantSigningKey: escrow not confirmed", StringComparison.Ordinal));
        notes.Should().Contain(n => n.Contains("DataAdmin:Key", StringComparison.Ordinal) && n.Contains("Escrow it too", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Detecting_a_mirror_lists_only_the_non_household_tenant_as_removable_with_its_token_and_records_failed()
    {
        var result = await Service().DetectDuplicatesAsync(default);

        var view = result.Value!;
        view.ExpectedMirrorRows.Should().Be(735);
        view.Pairs.Single().MatchesAdr.Should().BeTrue();
        view.Scope.Should().Contain("Primary shard only");
        view.Tenants.Single(t => t.IsHousehold).Removable.Should().BeFalse();
        var mirror = view.Tenants.Single(t => !t.IsHousehold);
        mirror.Removable.Should().BeTrue();
        mirror.Recommended.Should().BeTrue();
        mirror.ConfirmationToken.Should().Be("remove-222222222222");
        Stage(view.Overview, "duplicates").State.Should().Be(RehearsalState.Failed);
    }

    [Fact]
    public async Task Detecting_no_mirror_records_passed()
    {
        _dupes.HasPair = false;

        var view = (await Service().DetectDuplicatesAsync(default)).Value!;

        view.Tenants.Should().OnlyContain(t => !t.Removable);
        Stage(view.Overview, "duplicates").State.Should().Be(RehearsalState.Passed);
    }

    [Fact]
    public async Task A_snapshot_reports_a_fresh_verified_backup()
    {
        var result = await Service().SnapshotAsync(default);

        result.Value!.Ok.Should().BeTrue();
        result.Value.Backup.Fresh.Should().BeTrue();
    }

    [Fact]
    public async Task Removal_is_refused_until_the_escrow_rehearsal_has_passed()
    {
        var result = await Service().RemoveDuplicateAsync(FakeDuplicates.Mirror, "remove-222222222222", default);

        result.Status.Should().Be(409);
        result.Title.Should().Contain("escrow");
        _dupes.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task Removal_needs_the_exact_typed_token()
    {
        var service = Service();
        await service.ProveEscrowAsync(PastedKek, null, default);

        foreach (var wrong in new[] { null, "", "remove-222222222222 ", "REMOVE-222222222222", "remove-111111111111" })
        {
            (await service.RemoveDuplicateAsync(FakeDuplicates.Mirror, wrong, default)).Status.Should().Be(400);
        }

        _dupes.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusal_from_the_cleanup_changes_nothing_and_is_reported()
    {
        var service = Service();
        await service.ProveEscrowAsync(PastedKek, null, default);
        _dupes.Refuse = "No verified backup finished within the last 60 minutes.";

        var result = await service.RemoveDuplicateAsync(FakeDuplicates.Mirror, "remove-222222222222", default);

        result.Status.Should().Be(409);
        result.Detail.Should().Contain("No verified backup");
    }

    [Fact]
    public async Task A_confirmed_removal_after_the_escrow_proof_runs_once_and_records_passed()
    {
        var service = Service();
        await service.ProveEscrowAsync(PastedKek, null, default);

        var result = await service.RemoveDuplicateAsync(FakeDuplicates.Mirror, "remove-222222222222", default);

        result.Ok.Should().BeTrue();
        result.Value!.Ok.Should().BeTrue();
        result.Value.Rows.Should().Be(735);
        _dupes.Removals.Should().ContainSingle().Which.Tenant.Should().Be(FakeDuplicates.Mirror);
        Stage(result.Value.Overview, "duplicates").State.Should().Be(RehearsalState.Passed);
    }

    [Fact]
    public async Task Removal_is_refused_when_no_kek_is_configured_even_with_a_stored_pass()
    {
        _store.Flag("escrow", "status", "passed");
        _escrow.Available = false;

        var result = await Service().RemoveDuplicateAsync(FakeDuplicates.Mirror, "remove-222222222222", default);

        result.Status.Should().Be(409);
        result.Title.Should().Contain("No key-encryption key");
        _dupes.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task Removal_is_refused_after_a_failed_escrow_proof()
    {
        _escrow.Outcome = "not-proven";
        var service = Service();
        await service.ProveEscrowAsync(PastedKek, null, default);

        var result = await service.RemoveDuplicateAsync(FakeDuplicates.Mirror, "remove-222222222222", default);

        result.Status.Should().Be(409);
        _dupes.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task Stripe_passes_only_when_its_step_is_verified_and_a_provisioning_run_succeeded()
    {
        var service = Service();
        _store.Flag("stripe", "status", "passed");
        _store.Flag("stripe", "date", TestClock.Instant.ToString("o"));
        _store.Flag("stripe", "detail", "Created in test mode.");

        Stage(await service.GetOverviewAsync(default), "stripe").State.Should().Be(RehearsalState.NotRun, "the Stripe step is not verified");

        _store.Step(SetupRegistry.Stripe, SetupStepStatus.Verified);
        var stage = Stage(await service.GetOverviewAsync(default), "stripe");

        stage.State.Should().Be(RehearsalState.Passed);
        stage.Notes.Should().Contain(n => n.Contains("Stripe Tax", StringComparison.Ordinal) && n.Contains("manual", StringComparison.Ordinal));

        _store.Step(SetupRegistry.Stripe, SetupStepStatus.Failed, "bad key");
        Stage(await service.GetOverviewAsync(default), "stripe").State.Should().Be(RehearsalState.Failed);
    }

    [Fact]
    public async Task Email_passes_when_its_step_is_verified_and_a_test_send_succeeded_and_shows_the_dns_result()
    {
        var service = Service();
        _store.Step(SetupRegistry.Smtp, SetupStepStatus.Verified);
        _store.Flag("smtp", "send-status", "passed");
        _store.Flag("smtp", "send-date", TestClock.Instant.ToString("o"));
        _store.Flag("smtp", "dns-status", "warn");
        _store.Flag("smtp", "dns-detail", "1 item(s) need attention.");

        var stage = Stage(await service.GetOverviewAsync(default), "smtp");

        stage.State.Should().Be(RehearsalState.Passed);
        stage.Notes.Single().Should().Contain("warn").And.Contain("need attention");

        _store.Flag("smtp", "send-status", "failed");
        Stage(await service.GetOverviewAsync(default), "smtp").State.Should().Be(RehearsalState.Failed);
    }

    [Fact]
    public async Task The_verifier_passes_only_when_every_stage_passed_or_has_nothing_to_rehearse()
    {
        var service = Service();
        var verifier = new RehearsalSetupVerifier(service);
        var context = new SetupVerifyContext(SetupRegistry.Find(SetupRegistry.Rehearsal)!, new Dictionary<string, string?>(), new Dictionary<string, string?>(), false, null);

        var before = await verifier.VerifyAsync(context, default);
        before.Ok.Should().BeFalse();
        before.Message.Should().Contain("0 of 4").And.Contain("Key escrow");

        await service.ProveEscrowAsync(PastedKek, null, default);
        _dupes.HasPair = false;
        await service.DetectDuplicatesAsync(default);
        _store.Step(SetupRegistry.Stripe, SetupStepStatus.Verified);
        _store.Flag("stripe", "status", "passed");
        _store.Step(SetupRegistry.Smtp, SetupStepStatus.Verified);
        _store.Flag("smtp", "send-status", "passed");

        (await verifier.VerifyAsync(context, default)).Ok.Should().BeTrue();
    }
}
