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

/// <summary>A package from the catalogue (premium, business, ...); <c>Standalone</c> means it is bought instead of the base plan.</summary>
internal sealed record PackageStatus(string Id, string Name, decimal MonthlyPrice, bool Standalone, bool IncludesConnectivity, bool Held);

/// <summary>An add-on from the catalogue; <c>Held</c> is true while it is on the licence (a lapsed licence keeps the add-ons it had).</summary>
internal sealed record AddOnStatus(string Id, string Name, decimal MonthlyPrice, bool Held);

/// <summary>
/// Provider connectivity. <c>SyncAllowed</c> is the same answer the sync gate gives. <c>Reason</c> says why not, in words the page can show.
/// </summary>
internal sealed record ConnectivityStatus(bool Included, bool Paid, decimal MonthlyMinimum, bool SyncAllowed, string? Reason)
{
    /// <summary>True when connectivity can be bought without the base plan.</summary>
    public bool Standalone { get; init; }
}

/// <summary>One gated feature: whether this tenant may use it on this build, and when it first shipped.</summary>
internal sealed record FeatureStatus(
    string Key, string Name, string IntroducedInTrain, string Access, string? AddOnId, bool Allowed, string? Reason);

/// <summary>How a feature is unlocked, from configuration: the base plan, an add-on (named), or a package only.</summary>
internal static class FeatureAccessKind
{
    public const string BasePlan = "basePlan";
    public const string AddOn = "addOn";
    public const string Package = "package";
    public const string None = "none";
}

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
    LapseStatus Lapse)
{
    /// <summary>The configured packages and whether the tenant holds each.</summary>
    public IReadOnlyList<PackageStatus> Packages { get; init; } = [];
}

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
        var held = licence is null ? [] : EntitlementGrants.HeldAddOnIds(options, licence);
        var addOns = options.AddOns
            .Where(a => !string.IsNullOrWhiteSpace(a.Id))
            .Select(a => new AddOnStatus(
                a.Id!, a.Name ?? a.Id!, a.MonthlyPrice, held.Contains(a.Id!, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        var syncAllowed = entitlements.AllowsProviderSync();
        var connectivity = new ConnectivityStatus(
            options.Connectivity.Included,
            licence is not null && EntitlementGrants.ConnectivityEntitled(options, licence, active),
            options.Connectivity.MonthlyMinimum,
            syncAllowed,
            syncAllowed ? null : ConnectivityReason(state, options.Connectivity.Included, options.Connectivity.Standalone))
        {
            Standalone = options.Connectivity.Standalone,
        };

        var features = FeatureCatalogue.All
            .Select(f => ToFeature(f, entitlements.Allows(f.Key, appTrain), state, covered, appTrain, options))
            .ToList();

        var heldPackages = licence is null ? [] : EntitlementGrants.HeldPackages(options, licence).Select(p => p.Id!).ToList();
        var packages = options.Packages
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .Select(p => new PackageStatus(
                p.Id!, p.Name ?? p.Id!, p.MonthlyPrice, p.Standalone, p.IncludesConnectivity, heldPackages.Contains(p.Id!, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        return new SubscriptionStatus(
            state switch { SubscriptionState.Active => "active", SubscriptionState.Lapsed => "lapsed", _ => "never" },
            new PlanStatus(options.BasePlan.Name ?? "Base", options.BasePlan.MonthlyPrice, active && licence?.HasBasePlan == true),
            addOns,
            connectivity,
            paidThrough,
            appTrain.ToString(),
            covered?.ToString(),
            CoverageNote(state, covered, appTrain),
            features,
            new LapseStatus(state == SubscriptionState.Lapsed, state == SubscriptionState.Lapsed ? paidThrough : null, DataNote))
        {
            Packages = packages,
        };
    }

    private static FeatureStatus ToFeature(
        FeatureDefinition f,
        bool allowed,
        SubscriptionState state,
        ReleaseTrain? covered,
        ReleaseTrain appTrain,
        BillingOptions options)
    {
        var listsKey = (IEnumerable<string> keys) => keys.Contains(f.Key.Value, StringComparer.Ordinal);
        var addOn = options.AddOns.FirstOrDefault(a => listsKey(a.Features));
        var access = listsKey(options.BasePlan.Features) ? FeatureAccessKind.BasePlan
            : addOn is not null ? FeatureAccessKind.AddOn
            : options.Packages.Any(p => listsKey(p.Features)) ? FeatureAccessKind.Package
            : FeatureAccessKind.None;

        return new FeatureStatus(
            f.Key.Value,
            f.DisplayName ?? f.Key.Value,
            f.IntroducedInTrain.ToString(),
            access,
            access == FeatureAccessKind.AddOn ? addOn?.Id : null,
            allowed,
            allowed ? null : DenialReason(f, access, addOn, state, covered, appTrain));
    }

    private static string DenialReason(
        FeatureDefinition f, string access, AddOnOptions? addOn, SubscriptionState state, ReleaseTrain? covered, ReleaseTrain appTrain)
    {
        if (f.IntroducedInTrain > appTrain)
        {
            return $"Arrives in release {f.IntroducedInTrain}, which this version does not include yet.";
        }

        if (access == FeatureAccessKind.None)
        {
            return "Not part of any plan right now.";
        }

        if (access == FeatureAccessKind.AddOn && state != SubscriptionState.NeverSubscribed && addOn is not null)
        {
            return $"Needs the {addOn.Name ?? addOn.Id} add-on or a package that includes it.";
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

    private static string ConnectivityReason(SubscriptionState state, bool included, bool standalone) => state switch
    {
        SubscriptionState.NeverSubscribed => "Linking and syncing a bank needs a subscription.",
        SubscriptionState.Lapsed => "Bank sync is paused while your subscription is not active. Your existing data is untouched.",
        _ when !included && standalone => "Your subscription does not include bank connectivity. Add connectivity or choose a package that includes it.",
        _ when !included => "Your subscription does not include bank connectivity. Add connectivity to link banks and sync.",
        _ when included => "Your subscription does not include the base plan, which carries bank connectivity. Add the base plan or connectivity.",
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
