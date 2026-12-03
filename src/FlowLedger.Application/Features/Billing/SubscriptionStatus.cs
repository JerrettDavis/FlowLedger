namespace FlowLedger.Application.Features.Billing;

/// <summary>Where a tenant stands: never paid, paid now, or paid before and since lapsed.</summary>
internal enum SubscriptionState
{
    NeverSubscribed = 0,
    Active = 1,
    Lapsed = 2,
}

/// <summary>The base plan as the catalogue describes it, and whether the tenant holds it right now.</summary>
internal sealed record PlanStatus(string Name, decimal MonthlyPrice, bool Held);

/// <summary>An add-on from the catalogue; <c>Held</c> is true while it is on the licence (a lapsed licence keeps the add-ons it had).</summary>
internal sealed record AddOnStatus(string Id, string Name, decimal MonthlyPrice, bool Held);

/// <summary>
/// Provider connectivity. <c>SyncAllowed</c> is the same answer the sync gate gives. <c>Reason</c> says why not, in words the page can show.
/// </summary>
internal sealed record ConnectivityStatus(bool Included, bool Paid, decimal MonthlyMinimum, bool SyncAllowed, string? Reason);

/// <summary>One gated feature: whether this tenant may use it on this build, and when it first shipped.</summary>
internal sealed record FeatureStatus(
    string Key, string Name, string IntroducedInTrain, string Access, string? AddOnId, bool Allowed, string? Reason);

/// <summary>
/// What the page says about a lapse. There is no grace period: the fallback-version rule is the grace, so a lapsed licence keeps
/// everything up to <c>CoveredTrain</c>. <c>LapsedOn</c> is the instant paid time ran out (the exclusive end of the last paid period).
/// </summary>
internal sealed record LapseStatus(bool Lapsed, DateTimeOffset? LapsedOn, string DataNote);

/// <summary>
/// The signed-in tenant's subscription as the UI shows it (ADR 0024 B4). It carries no processor identifiers, price ids or secrets:
/// only catalogue names, public prices, dates and the entitlement answers.
/// </summary>
internal sealed record SubscriptionStatus(
    string State,
    PlanStatus Plan,
    IReadOnlyList<AddOnStatus> AddOns,
    ConnectivityStatus Connectivity,
    DateTimeOffset? PaidThrough,
    string AppReleaseTrain,
    string? CoveredTrain,
    string CoverageNote,
    IReadOnlyList<FeatureStatus> Features,
    LapseStatus Lapse);

/// <summary>
/// Builds <see cref="SubscriptionStatus"/> from the same pieces the gates use: <see cref="LicenceEvaluator"/> for active, lapsed and covered
/// train, <see cref="IEntitlementService"/> for each feature and for provider sync. Time comes from <see cref="TimeProvider"/>.
/// </summary>
internal sealed class SubscriptionStatusService(
    BillingOptions options, ILicenceProvider licences, IEntitlementService entitlements, TimeProvider time)
{
    internal const string DataNote = "Your data stays yours and export is always available, whatever your subscription status.";

    public SubscriptionStatus Current()
    {
        var now = time.GetUtcNow();
        var licence = licences.Current();
        var paidAny = licence is not null && licence.PaidPeriods.Any(p => p.End > p.Start && p.Start <= now);
        var active = licence is not null && LicenceEvaluator.IsActive(licence, now);
        var state = active ? SubscriptionState.Active : paidAny ? SubscriptionState.Lapsed : SubscriptionState.NeverSubscribed;

        var appTrain = entitlements.AppReleaseTrain;
        ReleaseTrain? covered = state switch
        {
            SubscriptionState.Active => appTrain,
            SubscriptionState.Lapsed => LicenceEvaluator.CoveredTrain(
                licence!, TrainSchedule.From(options), options.Licence.AccrualMode, options.Licence.MonthsPerTrain, now),
            _ => null,
        };

        var paidThrough = licence is null ? null : PaidThrough(licence, now, active);
        var held = licence?.AddOnIds ?? [];
        var addOns = options.AddOns
            .Where(a => !string.IsNullOrWhiteSpace(a.Id))
            .Select(a => new AddOnStatus(
                a.Id!, a.Name ?? a.Id!, a.MonthlyPrice, held.Contains(a.Id!, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        var syncAllowed = entitlements.AllowsProviderSync();
        var connectivity = new ConnectivityStatus(
            options.Connectivity.Included,
            options.Connectivity.Included ? active : licence?.ConnectivityPaid == true,
            options.Connectivity.MonthlyMinimum,
            syncAllowed,
            syncAllowed ? null : ConnectivityReason(state, options.Connectivity.Included));

        var features = FeatureCatalogue.All
            .Select(f => ToFeature(f, entitlements.Allows(f.Key, appTrain), state, covered, appTrain, held, options))
            .ToList();

        return new SubscriptionStatus(
            state switch { SubscriptionState.Active => "active", SubscriptionState.Lapsed => "lapsed", _ => "never" },
            new PlanStatus(options.BasePlan.Name ?? "Base", options.BasePlan.MonthlyPrice, active),
            addOns,
            connectivity,
            paidThrough,
            appTrain.ToString(),
            covered?.ToString(),
            CoverageNote(state, covered, appTrain),
            features,
            new LapseStatus(state == SubscriptionState.Lapsed, state == SubscriptionState.Lapsed ? paidThrough : null, DataNote));
    }

    private static FeatureStatus ToFeature(
        FeatureDefinition f,
        bool allowed,
        SubscriptionState state,
        ReleaseTrain? covered,
        ReleaseTrain appTrain,
        IReadOnlyCollection<string> held,
        BillingOptions options)
    {
        var access = f.Access switch
        {
            FeatureAccess.Free => "free",
            FeatureAccess.BasePlan => "basePlan",
            _ => "addOn",
        };

        return new FeatureStatus(
            f.Key.Value,
            f.DisplayName ?? f.Key.Value,
            f.IntroducedInTrain.ToString(),
            access,
            f.AddOnId,
            allowed,
            allowed ? null : DenialReason(f, state, covered, appTrain, held, options));
    }

    private static string DenialReason(
        FeatureDefinition f, SubscriptionState state, ReleaseTrain? covered, ReleaseTrain appTrain, IReadOnlyCollection<string> held, BillingOptions options)
    {
        if (f.IntroducedInTrain > appTrain)
        {
            return $"Arrives in release {f.IntroducedInTrain}, which this version does not include yet.";
        }

        if (f.Access == FeatureAccess.AddOn && (f.AddOnId is null || !held.Contains(f.AddOnId, StringComparer.OrdinalIgnoreCase)))
        {
            var name = options.AddOns.FirstOrDefault(a => string.Equals(a.Id, f.AddOnId, StringComparison.OrdinalIgnoreCase))?.Name ?? f.AddOnId;
            return $"Needs the {name} add-on.";
        }

        return state switch
        {
            SubscriptionState.NeverSubscribed => "Needs a subscription.",
            SubscriptionState.Lapsed => covered is null || f.IntroducedInTrain > covered.Value
                ? $"Introduced in release {f.IntroducedInTrain}, newer than your lapsed licence covers."
                : "Needs an active subscription.",
            _ => "Not available on your plan.",
        };
    }

    private static string ConnectivityReason(SubscriptionState state, bool included) => state switch
    {
        SubscriptionState.NeverSubscribed => "Linking and syncing a bank needs a subscription.",
        SubscriptionState.Lapsed => "Bank sync is paused while your subscription is not active. Your existing data is untouched.",
        _ when !included => "Your subscription does not include bank connectivity. Add connectivity to link banks and sync.",
        _ => "Bank sync is not available right now.",
    };

    private static string CoverageNote(SubscriptionState state, ReleaseTrain? covered, ReleaseTrain appTrain) => state switch
    {
        SubscriptionState.Active => $"Your subscription is active, so every feature up to release {appTrain} is included.",
        SubscriptionState.Lapsed when covered is { } c =>
            $"Your licence covers features up to release {c}; newer releases need an active subscription.",
        SubscriptionState.Lapsed => "Your paid time did not reach a feature release, so paid features need an active subscription.",
        _ => "Free features always work. Subscribe to unlock paid features and bank connectivity.",
    };

    /// <summary>
    /// The end of the unbroken paid run that covers <paramref name="now"/> while active, otherwise the end of the last paid period that started.
    /// Ends are exclusive: it is the first instant that is no longer paid.
    /// </summary>
    private static DateTimeOffset? PaidThrough(LicenceRecord licence, DateTimeOffset now, bool active)
    {
        var periods = licence.PaidPeriods.Where(p => p.End > p.Start && p.Start <= now).OrderBy(p => p.Start).ToList();
        if (periods.Count == 0)
        {
            return null;
        }

        if (!active)
        {
            return periods.Max(p => p.End);
        }

        var end = periods.First(p => now < p.End).End;
        foreach (var p in periods)
        {
            if (p.Start <= end && p.End > end)
            {
                end = p.End;
            }
        }

        return end;
    }
}
