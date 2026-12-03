namespace FlowLedger.Application.Features.Billing;

/// <summary>Which paid entitlement unlocks a feature.</summary>
internal enum FeatureAccess
{
    /// <summary>Available to everyone; only the app's own release train limits it.</summary>
    Free = 0,

    /// <summary>Needs the base plan.</summary>
    BasePlan = 1,

    /// <summary>Needs the named add-on (<see cref="FeatureDefinition.AddOnId"/>).</summary>
    AddOn = 2,
}

/// <summary>
/// A gated capability. <paramref name="IntroducedInTrain"/> is the feature train that first shipped it: a lapsed licence keeps the
/// feature only if its covered train is at least that new (ADR 0024).
/// <paramref name="GatesEndpoints"/> marks features exposed over HTTP; the architecture test requires an endpoint group
/// carrying <see cref="RequiresFeatureAttribute"/> for each of them, and for no unknown key.
/// <paramref name="DisplayName"/> is the human label shown on the subscription page (the key is used when it is null).
/// </summary>
internal sealed record FeatureDefinition(
    FeatureKey Key,
    ReleaseTrain IntroducedInTrain,
    FeatureAccess Access,
    string? AddOnId = null,
    bool GatesEndpoints = true,
    string? DisplayName = null);

/// <summary>The catalogue of gated features. Prices and plan membership are configuration; which feature exists and when it shipped is code.</summary>
internal static class FeatureCatalogue
{
    public static readonly FeatureKey TaxEstimator = FeatureKey.From("tax.estimator");

    public static IReadOnlyList<FeatureDefinition> All { get; } =
    [
        new(TaxEstimator, new ReleaseTrain(2026, 1), FeatureAccess.BasePlan, DisplayName: "Tax estimate"),
    ];

    public static FeatureDefinition? Find(FeatureKey key) => All.FirstOrDefault(f => f.Key == key);
}

/// <summary>
/// Marks an endpoint class (a <c>Map*Endpoints</c> host) as gated by one catalogue feature. The Api maps its group through
/// <c>RequireFeatureOf&lt;T&gt;()</c>, which reads this attribute, so the declaration and the runtime filter cannot drift apart.
/// A no-op while <c>Billing:Mode</c> is Disabled.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
internal sealed class RequiresFeatureAttribute(string featureKey) : Attribute
{
    public string FeatureKey { get; } = featureKey;
}
