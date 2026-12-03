namespace FlowLedger.Application.Features.Billing;

/// <summary>The current tenant's paid history. B1 has no store (ADR 0024 phasing): the default provider reports none, later phases read the directory store.</summary>
internal interface ILicenceProvider
{
    LicenceRecord? Current();
}

/// <summary>No licence on record: with billing Enabled only free features pass; with billing Disabled nothing is consulted.</summary>
internal sealed class NoLicenceProvider : ILicenceProvider
{
    public LicenceRecord? Current() => null;
}

/// <summary>The one entitlement gate used by endpoints and UI (ADR 0024).</summary>
internal interface IEntitlementService
{
    /// <summary>False when <c>Billing:Mode</c> is Disabled: every feature is on and nothing else here is consulted.</summary>
    bool Enabled { get; }

    /// <summary>The feature train this build ships.</summary>
    ReleaseTrain AppReleaseTrain { get; }

    /// <summary>
    /// Whether the feature may be used by an app of <paramref name="appReleaseTrain"/>. Fails closed when billing is Enabled: an unknown
    /// feature, a missing licence or a missing add-on all deny.
    /// </summary>
    bool Allows(FeatureKey featureKey, ReleaseTrain appReleaseTrain);

    /// <summary>
    /// Whether provider sync may run. Connectivity is never part of the fallback licence: it needs a licence that is active now (and,
    /// unless connectivity is included in the base plan, the separate connectivity entitlement). Data is kept either way.
    /// </summary>
    bool AllowsProviderSync();
}

internal sealed class EntitlementService(
    BillingOptions options, ILicenceProvider licences, TimeProvider time, IReadOnlyList<FeatureDefinition>? catalogue = null) : IEntitlementService
{
    public bool Enabled => options.Mode == BillingMode.Enabled;

    public ReleaseTrain AppReleaseTrain =>
        ReleaseTrain.TryParse(options.AppReleaseTrain, out var train) ? train : default;

    public bool Allows(FeatureKey featureKey, ReleaseTrain appReleaseTrain)
    {
        if (!Enabled)
        {
            return true;
        }

        if ((catalogue ?? FeatureCatalogue.All).FirstOrDefault(f => f.Key == featureKey) is not { } feature || feature.IntroducedInTrain > appReleaseTrain)
        {
            return false;   // unknown, or newer than this build
        }

        if (feature.Access == FeatureAccess.Free)
        {
            return true;
        }

        if (licences.Current() is not { } licence || !HoldsPlan(feature, licence))
        {
            return false;
        }

        var now = time.GetUtcNow();
        if (LicenceEvaluator.IsActive(licence, now))
        {
            return true;
        }

        var covered = LicenceEvaluator.CoveredTrain(licence, TrainSchedule.From(options), options.Licence.AccrualMode, options.Licence.MonthsPerTrain, now);
        return covered is { } train && feature.IntroducedInTrain <= train;
    }

    public bool AllowsProviderSync()
    {
        if (!Enabled)
        {
            return true;
        }

        return licences.Current() is { } licence
            && LicenceEvaluator.IsActive(licence, time.GetUtcNow())
            && (options.Connectivity.Included || licence.ConnectivityPaid);
    }

    private static bool HoldsPlan(FeatureDefinition feature, LicenceRecord licence) =>
        feature.Access != FeatureAccess.AddOn
        || (feature.AddOnId is { } id && licence.AddOnIds.Contains(id, StringComparer.OrdinalIgnoreCase));
}
