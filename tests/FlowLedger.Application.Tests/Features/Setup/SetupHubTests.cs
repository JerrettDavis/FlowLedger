using FlowLedger.Application.Features.Setup;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>
/// The onboarding hub (#338): every step and rehearsal in dependency order, a status and blockers for each, and one next action that is never a blocked
/// item. Also what <c>/ready</c> may say about the wizard. The hub is a view over the real services; only the ports are fakes.
/// </summary>
public sealed class SetupHubTests
{
    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public Dictionary<string, SetupStepState> States { get; } = [];

        public bool CanStoreSecrets => true;

        public Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStepState>>([.. States.Values]);

        public Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStoredValue>>([.. Values.Values]);

        public Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;

        public Task SetStateAsync(SetupStepState state, CancellationToken ct)
        {
            States[state.StepId] = state;
            return Task.CompletedTask;
        }

        public void Step(string id, SetupStepStatus status, string? error = null) =>
            States[id] = new SetupStepState(id, status, status == SetupStepStatus.Verified ? TestClock.Instant : null, error, TestClock.Instant);

        public void Flag(string stage, string name, string value) =>
            Values[SetupRegistry.RehearsalFlag(stage, name)] = new SetupStoredValue(SetupRegistry.RehearsalFlag(stage, name), SetupRegistry.Rehearsal, value, false, TestClock.Instant);
    }

    private sealed class Host : ISetupHost
    {
        public Dictionary<string, string> Config { get; } = [];

        public bool IsEnabled { get; set; } = true;

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => IsEnabled;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => Config.GetValueOrDefault(configKey);
    }

    private sealed class Escrow : IEscrowRehearsal
    {
        public bool Available { get; set; } = true;

        public string? CurrentKekId => "kek-current";

        public string? DirectoryKeyId => null;

        public Task<EscrowProof> ProveAsync(string pastedKek, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Duplicates : IDuplicateTenantRehearsal
    {
        public Task<DuplicateDetection> DetectAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<BackupFacts?> LatestBackupAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<BackupFacts> SnapshotAsync(CancellationToken ct) => throw new NotSupportedException();

        public string ConfirmationTokenFor(Guid tenantId) => throw new NotSupportedException();

        public Task<DuplicateRemoval> RemoveAsync(Guid tenantId, string confirmation, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoBilling : ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending) => [];
    }

    private readonly MemoryStore _store = new();
    private readonly Host _host = new();
    private readonly Escrow _escrow = new();

    private SetupService Setup() => new(_store, _host, [], new NoBilling(), TestClock.Provider, NullLogger<SetupService>.Instance);

    private RehearsalService Rehearsals() => new(_store, TestClock.Provider, NullLogger<RehearsalService>.Instance, _escrow, new Duplicates());

    private Task<SetupHubView> HubAsync() => new SetupHubService(Setup(), Rehearsals()).GetAsync(default);

    private static SetupHubItem Item(SetupHubView hub, string id) => hub.Items.Single(i => i.Id == id);

    private static IEnumerable<string> RequiredStepIds => SetupRegistry.Steps.Where(s => !s.Optional && s.Id != SetupRegistry.GoLive).Select(s => s.Id);

    private void VerifyRequiredSteps()
    {
        foreach (var id in RequiredStepIds)
        {
            _store.Step(id, SetupStepStatus.Verified);
        }
    }

    private void PassEveryRehearsal()
    {
        _store.Step(SetupRegistry.Stripe, SetupStepStatus.Verified);
        _store.Step(SetupRegistry.Smtp, SetupStepStatus.Verified);
        foreach (var stage in new[] { RehearsalStages.Escrow, RehearsalStages.Duplicates, RehearsalStages.Stripe })
        {
            _store.Flag(stage, "status", RehearsalState.Passed);
            _store.Flag(stage, "date", RehearsalFlags.Date(TestClock.Instant));
        }

        _store.Flag(RehearsalStages.Smtp, "send-status", RehearsalState.Passed);
        _store.Flag(RehearsalStages.Smtp, "send-date", RehearsalFlags.Date(TestClock.Instant));
    }

    [Fact]
    public async Task Every_step_and_all_four_rehearsals_are_listed_once_in_dependency_order()
    {
        var hub = await HubAsync();

        var stepIds = hub.Items.Where(i => i.Kind == "step").Select(i => i.Id).ToList();
        stepIds.Should().BeEquivalentTo(SetupRegistry.Steps.Where(s => s.Kind != SetupStepKind.Rehearsal).Select(s => s.Id));
        hub.Items.Where(i => i.Kind == "rehearsal").Select(i => i.Id)
            .Should().Equal("rehearsal:escrow", "rehearsal:duplicates", "rehearsal:stripe", "rehearsal:smtp");
        hub.Items.Select(i => i.Order).Should().Equal(Enumerable.Range(1, hub.Items.Count));
        hub.Items.Select(i => i.Id).Should().OnlyHaveUniqueItems();

        var position = hub.Items.Select((item, index) => (item.Id, index)).ToDictionary(t => t.Id, t => t.index);
        foreach (var step in SetupRegistry.Steps.Where(s => s.Kind != SetupStepKind.Rehearsal))
        {
            foreach (var required in step.Requires)
            {
                position[required].Should().BeLessThan(position[step.Id], $"{step.Id} builds on {required}");
            }
        }

        position["rehearsal:escrow"].Should().BeLessThan(position["rehearsal:duplicates"]);
        position["rehearsal:smtp"].Should().BeLessThan(position[SetupRegistry.GoLive], "rehearsals come before go-live");
    }

    [Fact]
    public async Task A_fresh_install_starts_at_the_public_address_and_blocks_what_builds_on_it()
    {
        var hub = await HubAsync();

        hub.Next!.ItemId.Should().Be(SetupRegistry.PublicBaseUrl);
        hub.Next.Action.Route.Should().Be("/setup?step=public-base-url");
        hub.Headline.Should().StartWith("Next: Start ");
        Item(hub, SetupRegistry.PublicBaseUrl).IsNext.Should().BeTrue();
        hub.Items.Count(i => i.IsNext).Should().Be(1);

        var keys = Item(hub, SetupRegistry.Keys);
        keys.Status.Should().Be(HubStatus.Blocked);
        keys.BlockedBy.Select(b => b.Id).Should().Equal(SetupRegistry.PublicBaseUrl);
        keys.Action.Route.Should().Be("/setup?step=public-base-url", "a blocked item sends the operator to what blocks it");
        Item(hub, SetupRegistry.Turnstile).Status.Should().Be(HubStatus.Blocked);
        Item(hub, SetupRegistry.SimpleFin).Status.Should().Be(HubStatus.Optional, "an optional step with nothing in its way");
        Item(hub, SetupRegistry.SimpleFin).Optional.Should().BeTrue();
    }

    [Fact]
    public async Task Status_follows_the_step_and_a_blocked_item_is_never_next()
    {
        _store.Step(SetupRegistry.PublicBaseUrl, SetupStepStatus.Verified);
        _store.Step(SetupRegistry.Keys, SetupStepStatus.InProgress);
        _store.Step(SetupRegistry.Smtp, SetupStepStatus.Failed, "535 authentication failed");

        var hub = await HubAsync();

        Item(hub, SetupRegistry.PublicBaseUrl).Status.Should().Be(HubStatus.Verified);
        Item(hub, SetupRegistry.Keys).Status.Should().Be(HubStatus.InProgress);
        var smtp = Item(hub, SetupRegistry.Smtp);
        smtp.Status.Should().Be(HubStatus.Failed, "failed outranks blocked");
        smtp.Detail.Should().Contain("535 authentication failed");
        hub.Next!.ItemId.Should().Be(SetupRegistry.Keys, "the first required step in order that is open");
        hub.Items.Where(i => i.Status == HubStatus.Blocked).Select(i => i.Id).Should().NotContain(hub.Next.ItemId);
    }

    [Fact]
    public async Task With_every_required_step_verified_the_next_action_is_a_rehearsal_not_go_live()
    {
        VerifyRequiredSteps();

        var hub = await HubAsync();

        hub.VerifiedCount.Should().Be(hub.TotalCount - 1, "go-live is the one required step left");
        hub.Next!.ItemId.Should().Be("rehearsal:escrow");
        hub.Next.Why.Should().Contain("Recommended");
        Item(hub, "rehearsal:escrow").Optional.Should().BeTrue("a rehearsal never gates anything");
        Item(hub, "rehearsal:duplicates").Status.Should().Be(HubStatus.Blocked);
        Item(hub, "rehearsal:duplicates").BlockedBy.Select(b => b.Id).Should().Equal("rehearsal:escrow");
    }

    [Fact]
    public async Task A_rehearsal_that_cannot_run_on_this_host_is_blocked_with_a_reason_and_is_not_next()
    {
        VerifyRequiredSteps();
        _escrow.Available = false;

        var hub = await HubAsync();

        var escrow = Item(hub, "rehearsal:escrow");
        escrow.Status.Should().Be(HubStatus.Blocked);
        escrow.Detail.Should().Contain("KEK");
        hub.Next!.ItemId.Should().NotBe("rehearsal:escrow").And.NotBe("rehearsal:duplicates");
    }

    [Fact]
    public async Task Once_every_rehearsal_has_passed_the_next_action_is_go_live()
    {
        VerifyRequiredSteps();
        PassEveryRehearsal();

        var hub = await HubAsync();

        hub.RehearsalsPassed.Should().Be(hub.RehearsalsTotal);
        hub.Items.Where(i => i.Kind == "rehearsal").Should().OnlyContain(i => i.Status == HubStatus.Verified);
        hub.Next!.ItemId.Should().Be(SetupRegistry.GoLive);
        Item(hub, SetupRegistry.GoLive).Detail.Should().Contain("Sign-up: Invite: ready");
    }

    [Fact]
    public async Task When_everything_is_done_there_is_no_next_action_and_the_headline_says_so()
    {
        VerifyRequiredSteps();
        PassEveryRehearsal();
        _store.Step(SetupRegistry.GoLive, SetupStepStatus.Verified);

        var hub = await HubAsync();

        hub.Next.Should().BeNull();
        hub.Items.Should().NotContain(i => i.IsNext);
        hub.Headline.Should().StartWith("Everything is set up");
    }

    [Fact]
    public async Task The_hub_carries_no_secret_value()
    {
        _store.Values["Billing:Stripe:SecretKey"] = new SetupStoredValue("Billing:Stripe:SecretKey", SetupRegistry.Stripe, "sk_test_FAKE_hub_secret", true, TestClock.Instant);

        var hub = await HubAsync();

        System.Text.Json.JsonSerializer.Serialize(hub).Should().NotContain("sk_test_FAKE_hub_secret");
    }

    // ── what /ready may say ──────────────────────────────────────────────────

    [Fact]
    public async Task Readiness_lists_required_open_steps_by_title_and_counts_optional_ones_without_naming_them()
    {
        var readiness = await Setup().GetReadinessAsync(default);

        readiness.Enabled.Should().BeTrue();
        readiness.IncompleteRequired.Should().Contain("Public address").And.Contain("Go live");
        readiness.IncompleteRequired.Should().NotContain(SetupRegistry.Find(SetupRegistry.SimpleFin)!.Title);
        readiness.IncompleteOptionalCount.Should().Be(SetupRegistry.Steps.Count(s => s.Optional));
        readiness.ModeIncomplete.Should().BeFalse("nothing is switched on");
    }

    [Fact]
    public async Task A_mode_that_is_on_without_its_steps_is_incomplete_only_once_the_wizard_is_in_use()
    {
        _host.Config["Signup:Mode"] = "Open";

        var untouched = await Setup().GetReadinessAsync(default);
        untouched.ModeBlockers.Should().ContainSingle().Which.Should().Contain("Sign-up Open").And.Contain("Bot protection");
        untouched.ModeIncomplete.Should().BeFalse("an environment-only installation never uses the wizard, so its empty state says nothing");

        _store.Step(SetupRegistry.PublicBaseUrl, SetupStepStatus.Verified);
        var inUse = await Setup().GetReadinessAsync(default);
        inUse.ModeIncomplete.Should().BeTrue();
        inUse.ModeBlockers.Single().Should().NotContain("Public address", "only the steps still missing are named");
    }

    [Fact]
    public async Task A_mode_whose_steps_are_all_verified_is_not_incomplete()
    {
        _host.Config["Signup:Mode"] = "Invite";
        _host.Config["Billing:Mode"] = "Disabled";
        foreach (var id in new[] { SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Smtp })
        {
            _store.Step(id, SetupStepStatus.Verified);
        }

        var readiness = await Setup().GetReadinessAsync(default);

        readiness.ModeBlockers.Should().BeEmpty();
        readiness.ModeIncomplete.Should().BeFalse();
    }

    [Fact]
    public async Task A_switched_off_wizard_reports_nothing()
    {
        _host.IsEnabled = false;

        var readiness = await Setup().GetReadinessAsync(default);

        readiness.Should().Be(SetupReadiness.Off);
        readiness.ModeIncomplete.Should().BeFalse();
    }
}
