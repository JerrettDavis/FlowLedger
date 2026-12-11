namespace FlowLedger.Application.Features.Setup;

/// <summary>Status words of a hub item. A colour is never the only signal: the UI prints the word.</summary>
internal static class HubStatus
{
    public const string Verified = "verified";
    public const string InProgress = "in-progress";
    public const string Failed = "failed";
    public const string Blocked = "blocked";
    public const string NotStarted = "not-started";

    /// <summary>Optional, not started and not blocked: the operator can skip it.</summary>
    public const string Optional = "optional";
}

/// <summary>Where one click takes the operator. <see cref="Route"/> is a relative web route (<c>/setup?step=smtp</c>).</summary>
internal sealed record SetupHubAction(string Label, string Route);

internal sealed record SetupHubBlocker(string Id, string Title);

/// <param name="Kind">"step" (a wizard step) or "rehearsal" (one pre-flight rehearsal stage).</param>
/// <param name="Optional">Not needed to finish the required steps. Rehearsals are recommended, never required.</param>
/// <param name="BlockedBy">What to finish first. Empty unless the item is blocked.</param>
internal sealed record SetupHubItem(
    string Id,
    string Kind,
    int Order,
    string Title,
    string Group,
    string Status,
    bool Optional,
    string Detail,
    IReadOnlyList<SetupHubBlocker> BlockedBy,
    SetupHubAction Action,
    bool IsNext);

/// <summary>The single answer to "what do I do next?".</summary>
internal sealed record SetupHubNext(string ItemId, string Title, string Why, SetupHubAction Action);

internal sealed record SetupHubView(
    IReadOnlyList<SetupHubItem> Items,
    int VerifiedCount,
    int TotalCount,
    int RehearsalsPassed,
    int RehearsalsTotal,
    string Headline,
    SetupHubNext? Next,
    IReadOnlyList<SetupGate> Gates);

/// <summary>What <c>/ready</c> may say about the wizard: titles and counts only (see <see cref="SetupService.GetReadinessAsync"/>).</summary>
/// <param name="WizardInUse">Any step has recorded progress. An installation configured purely by environment never touches the wizard, so its empty state says nothing.</param>
/// <param name="ModeBlockers">Switched-on modes that lack a verified step, each as one sentence of step titles.</param>
internal sealed record SetupReadiness(bool Enabled, bool WizardInUse, IReadOnlyList<string> IncompleteRequired, int IncompleteOptionalCount, IReadOnlyList<string> ModeBlockers)
{
    public static SetupReadiness Off { get; } = new(false, false, [], 0, []);

    /// <summary>True only when a mode is switched on without the steps it needs AND the operator has been using the wizard.</summary>
    public bool ModeIncomplete => Enabled && WizardInUse && ModeBlockers.Count > 0;
}

/// <summary>
/// The onboarding hub (#338): every wizard step and every pre-flight rehearsal in dependency order, with live status, what blocks each, and the one next
/// action. It adds nothing of its own to the data: it is a view over <see cref="SetupService.GetOverviewAsync"/> and
/// <see cref="RehearsalService.GetOverviewAsync"/>, whose blocking rules (<c>Requires</c>, rehearsal prerequisites) it reads rather than repeats.
/// </summary>
internal sealed class SetupHubService(SetupService setup, RehearsalService rehearsals)
{
    public async Task<SetupHubView> GetAsync(CancellationToken ct) =>
        SetupHubBuilder.Build(await setup.GetOverviewAsync(ct), await rehearsals.GetOverviewAsync(ct));
}

internal static class SetupHubBuilder
{
    private const string RehearsalPrefix = "rehearsal:";

    public static string StepRoute(string stepId) => $"/setup?step={Uri.EscapeDataString(stepId)}";

    public static SetupHubView Build(SetupOverview overview, RehearsalOverview rehearsals)
    {
        ArgumentNullException.ThrowIfNull(overview);
        ArgumentNullException.ThrowIfNull(rehearsals);

        var titles = overview.Steps.ToDictionary(s => s.Id, s => s.Title, StringComparer.Ordinal);
        var verifiedSteps = overview.Steps.Where(s => s.Status == nameof(SetupStepStatus.Verified)).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var items = new List<SetupHubItem>();

        foreach (var step in overview.Steps)
        {
            if (string.Equals(step.Kind, nameof(SetupStepKind.Rehearsal), StringComparison.Ordinal))
            {
                // The rehearsal step is its four stages, listed individually at the same place in the order.
                foreach (var stage in rehearsals.Stages.OrderBy(s => s.Order))
                {
                    items.Add(StageItem(stage, step, titles, verifiedSteps, rehearsals));
                }

                continue;
            }

            items.Add(StepItem(step, titles, verifiedSteps, overview));
        }

        var ordered = items.Select((item, index) => item with { Order = index + 1 }).ToList();
        var next = ChooseNext(ordered, overview);
        if (next is not null)
        {
            ordered = [.. ordered.Select(i => i with { IsNext = i.Id == next.ItemId })];
        }

        return new SetupHubView(
            ordered, overview.VerifiedCount, overview.TotalCount, rehearsals.PassedCount, rehearsals.TotalCount,
            Headline(overview, rehearsals, next), next, overview.Gates);
    }

    private static SetupHubItem StepItem(SetupStepView step, Dictionary<string, string> titles, HashSet<string> verified, SetupOverview overview)
    {
        var blockers = step.Requires.Where(r => !verified.Contains(r)).Select(r => new SetupHubBlocker(r, titles.GetValueOrDefault(r, r))).ToList();
        var status = StepStatus(step, blockers.Count > 0);
        var detail = status switch
        {
            HubStatus.Failed => "The last check failed: " + (string.IsNullOrWhiteSpace(step.Message) ? "open the step to see why." : step.Message),
            HubStatus.Blocked => $"Finish {string.Join(", ", blockers.Select(b => b.Title))} first; this step builds on it.",
            _ when step.Id == SetupRegistry.GoLive => GoLiveDetail(overview.Gates),
            _ => step.Summary,
        };
        return new SetupHubItem(step.Id, "step", 0, step.Title, step.Group, status, step.Optional, detail, status == HubStatus.Blocked ? blockers : [], ActionFor(step.Id, step.Title, status, blockers), false);
    }

    private static string StepStatus(SetupStepView step, bool blocked)
    {
        if (step.Status == nameof(SetupStepStatus.Verified))
        {
            return HubStatus.Verified;
        }

        if (step.Status == nameof(SetupStepStatus.Failed))
        {
            return HubStatus.Failed;
        }

        if (blocked)
        {
            return HubStatus.Blocked;
        }

        if (step.Status == nameof(SetupStepStatus.InProgress))
        {
            return HubStatus.InProgress;
        }

        return step.Optional ? HubStatus.Optional : HubStatus.NotStarted;
    }

    private static SetupHubItem StageItem(RehearsalStageView stage, SetupStepView host, Dictionary<string, string> titles, HashSet<string> verifiedSteps, RehearsalOverview all)
    {
        var done = stage.State is RehearsalState.Passed or RehearsalState.NotApplicable;
        var blockers = new List<SetupHubBlocker>();
        var blocked = !done && stage.State != RehearsalState.Failed && stage.Prerequisite is not null;
        if (blocked)
        {
            foreach (var id in StageDependencies(stage.Id).Where(d => d.Step ? !verifiedSteps.Contains(d.Id) : !StagePassed(all, d.Id)))
            {
                blockers.Add(new SetupHubBlocker(id.Step ? id.Id : RehearsalPrefix + id.Id, id.Step ? titles.GetValueOrDefault(id.Id, id.Id) : all.Stages.First(s => s.Id == id.Id).Title));
            }
        }

        var status = done ? HubStatus.Verified
            : stage.State == RehearsalState.Failed ? HubStatus.Failed
            : blocked ? HubStatus.Blocked
            : HubStatus.Optional;
        var detail = blocked ? stage.Prerequisite! : stage.Detail;
        var action = status switch
        {
            HubStatus.Blocked when blockers.Count > 0 => BlockerAction(blockers[0]),
            HubStatus.Blocked => new SetupHubAction($"Read what {stage.Title} needs", StepRoute(host.Id)),
            HubStatus.Failed => new SetupHubAction($"Fix {stage.Title}", StepRoute(host.Id)),
            HubStatus.Verified => new SetupHubAction($"Review {stage.Title}", StepRoute(host.Id)),
            _ => new SetupHubAction($"Run {stage.Title}", StepRoute(host.Id)),
        };
        return new SetupHubItem(RehearsalPrefix + stage.Id, "rehearsal", 0, "Rehearsal: " + stage.Title, host.Group, status, true, detail, blockers, action, false);
    }

    private static bool StagePassed(RehearsalOverview all, string stageId) =>
        all.Stages.FirstOrDefault(s => s.Id == stageId)?.State is RehearsalState.Passed or RehearsalState.NotApplicable;

    /// <summary>What each stage builds on, read off the stage's own prerequisite text in <see cref="RehearsalService"/>: a step id, or a stage id.</summary>
    private static IEnumerable<(bool Step, string Id)> StageDependencies(string stageId) => stageId switch
    {
        RehearsalStages.Escrow => [(true, SetupRegistry.Keys)],
        RehearsalStages.Duplicates => [(false, RehearsalStages.Escrow)],
        RehearsalStages.Stripe => [(true, SetupRegistry.Stripe)],
        RehearsalStages.Smtp => [(true, SetupRegistry.Smtp)],
        _ => [],
    };

    private static SetupHubAction ActionFor(string stepId, string title, string status, List<SetupHubBlocker> blockers) => status switch
    {
        HubStatus.Verified => new SetupHubAction($"Review {title}", StepRoute(stepId)),
        HubStatus.Failed => new SetupHubAction($"Fix {title}", StepRoute(stepId)),
        HubStatus.InProgress => new SetupHubAction($"Continue {title}", StepRoute(stepId)),
        HubStatus.Blocked when blockers.Count > 0 => BlockerAction(blockers[0]),
        HubStatus.Optional => new SetupHubAction($"Set up {title} (optional)", StepRoute(stepId)),
        _ => new SetupHubAction($"Start {title}", StepRoute(stepId)),
    };

    private static SetupHubAction BlockerAction(SetupHubBlocker blocker) =>
        blocker.Id.StartsWith(RehearsalPrefix, StringComparison.Ordinal)
            ? new SetupHubAction($"Do {blocker.Title} first", StepRoute(SetupRegistry.Rehearsal))
            : new SetupHubAction($"Do {blocker.Title} first", StepRoute(blocker.Id));

    private static string GoLiveDetail(IReadOnlyList<SetupGate> gates)
    {
        var parts = gates.Select(g => g.Ready ? $"{g.Label}: ready" : $"{g.Label}: not yet");
        return "Choose who may sign up and whether billing is on. " + string.Join("; ", parts) + ".";
    }

    /// <summary>
    /// Order of preference: a required step (not go-live) that is failed, in progress or not started and is not blocked; then a recommended rehearsal that is not
    /// passed and not blocked; then go-live. A blocked item is never chosen: its first blocker is, because that is the actionable one.
    /// </summary>
    private static SetupHubNext? ChooseNext(List<SetupHubItem> items, SetupOverview overview)
    {
        static bool Open(SetupHubItem i) => i.Status is HubStatus.Failed or HubStatus.InProgress or HubStatus.NotStarted;

        var required = items.FirstOrDefault(i => i.Kind == "step" && !i.Optional && i.Id != SetupRegistry.GoLive && Open(i));
        if (required is not null)
        {
            return Next(required, $"Required: {overview.VerifiedCount} of {overview.TotalCount} required steps are verified.");
        }

        var rehearsal = items.FirstOrDefault(i => i.Kind == "rehearsal" && i.Status is HubStatus.Failed or HubStatus.Optional);
        if (rehearsal is not null)
        {
            return Next(rehearsal, "Recommended before real customers arrive: rehearse it while nothing is at stake.");
        }

        var goLive = items.FirstOrDefault(i => i.Id == SetupRegistry.GoLive);
        if (goLive is not null && goLive.Status != HubStatus.Verified)
        {
            return goLive.Status == HubStatus.Blocked && goLive.BlockedBy.Count > 0
                ? Next(items.First(i => i.Id == goLive.BlockedBy[0].Id), "It must be verified before you can go live.")
                : Next(goLive, "The last step: choose who may sign up and whether billing is on.");
        }

        // Everything required is done and every rehearsal that can run has run. Blocked rehearsals have a blocker that is itself unfinished only when an
        // optional step stands in the way; surface that rather than claiming completion.
        var blockedRehearsal = items.FirstOrDefault(i => i.Kind == "rehearsal" && i.Status == HubStatus.Blocked && i.BlockedBy.Count > 0);
        return blockedRehearsal is null ? null : Next(blockedRehearsal, "Recommended before real customers arrive; one thing stands in its way.");
    }

    private static SetupHubNext Next(SetupHubItem item, string why) => new(item.Id, item.Title, why, item.Action);

    private static string Headline(SetupOverview overview, RehearsalOverview rehearsals, SetupHubNext? next) =>
        next is not null
            ? $"Next: {next.Action.Label}."
            : $"Everything is set up: {overview.VerifiedCount} of {overview.TotalCount} required steps verified, {rehearsals.PassedCount} of {rehearsals.TotalCount} rehearsals passed.";
}
