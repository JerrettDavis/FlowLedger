namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// A gated capability. <paramref name="IntroducedInTrain"/> is the feature train that first shipped it: a lapsed licence keeps the
/// feature only if its covered train is at least that new (ADR 0024). Which plan, package or add-on grants it is configuration
/// (<c>Billing:BasePlan:Features</c>, <c>Billing:AddOns:*:Features</c>, <c>Billing:Packages:*:Features</c>), never code.
/// <paramref name="GatesEndpoints"/> marks features exposed over HTTP; the architecture test requires an endpoint group
/// carrying <see cref="RequiresFeatureAttribute"/> for each of them, and for no unknown key. Features with no endpoint yet (the base
/// groups, business accounts) are listed so the catalogue is transparent, and are not enforced anywhere until an endpoint adopts them.
/// <paramref name="DisplayName"/> is the human label shown on the subscription page (the key is used when it is null).
/// </summary>
internal sealed record FeatureDefinition(
    FeatureKey Key,
    ReleaseTrain IntroducedInTrain,
    bool GatesEndpoints = true,
    string? DisplayName = null);

/// <summary>The catalogue of gated features. Prices and plan membership are configuration; which feature exists and when it shipped is code.</summary>
internal static class FeatureCatalogue
{
    public static readonly FeatureKey TaxEstimator = FeatureKey.From("tax.estimator");

    /// <summary>Business accounts (separate business ledgers and their tax). No endpoint is gated by it yet.</summary>
    public static readonly FeatureKey BusinessAccounts = FeatureKey.From("business.accounts");

    private static readonly ReleaseTrain FirstTrain = new(2026, 1);

    public static IReadOnlyList<FeatureDefinition> All { get; } =
    [
        new(TaxEstimator, FirstTrain, DisplayName: "Tax estimate"),
        new(BusinessAccounts, FirstTrain, GatesEndpoints: false, DisplayName: "Business accounts"),
        new(FeatureKey.From("core.dashboard"), FirstTrain, GatesEndpoints: false, DisplayName: "Dashboard"),
        new(FeatureKey.From("core.money"), FirstTrain, GatesEndpoints: false, DisplayName: "Money"),
        new(FeatureKey.From("core.plan"), FirstTrain, GatesEndpoints: false, DisplayName: "Plan"),
        new(FeatureKey.From("core.analyze"), FirstTrain, GatesEndpoints: false, DisplayName: "Analyze"),
        new(FeatureKey.From("core.organize"), FirstTrain, GatesEndpoints: false, DisplayName: "Organize"),
        new(FeatureKey.From("integrations.base"), FirstTrain, GatesEndpoints: false, DisplayName: "Base integrations"),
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
