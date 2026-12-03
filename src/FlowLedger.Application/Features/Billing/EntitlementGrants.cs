namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// What a licence grants, read from configuration: the base plan, the held packages and the add-ons (held directly or included in a package) each
/// list their feature keys, and connectivity comes from the connectivity Price, the base plan (when included) or a package that includes it.
/// Pure and shared by the entitlement gate, the sync gate and the subscription status so the three can never disagree.
/// </summary>
internal static class EntitlementGrants
{
    /// <summary>True when the base plan, a held package or a held add-on lists <paramref name="key"/>.</summary>
    public static bool Grants(BillingOptions options, LicenceRecord licence, FeatureKey key)
    {
        if (licence.HasBasePlan && Lists(options.BasePlan.Features, key))
        {
            return true;
        }

        if (HeldPackages(options, licence).Any(p => Lists(p.Features, key)))
        {
            return true;
        }

        return HeldAddOnIds(options, licence).Any(id =>
            options.AddOns.FirstOrDefault(a => Same(a.Id, id)) is { } addOn && Lists(addOn.Features, key));
    }

    /// <summary>The add-on ids in effect: the ones on the licence plus those every held package includes.</summary>
    public static IReadOnlyCollection<string> HeldAddOnIds(BillingOptions options, LicenceRecord licence) =>
        [.. licence.AddOnIds.Concat(HeldPackages(options, licence).SelectMany(p => p.IncludesAddOns)).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The configured packages the licence holds (an id that is no longer configured grants nothing).</summary>
    public static IEnumerable<PackageOptions> HeldPackages(BillingOptions options, LicenceRecord licence) =>
        options.Packages.Where(p => licence.Packages.Contains(p.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Whether provider connectivity is entitled. <paramref name="active"/> is whether paid time covers now: the base plan and packages only
    /// carry connectivity while paid, and the connectivity Price flag is only ever set on a subscription that is billing.
    /// </summary>
    public static bool ConnectivityEntitled(BillingOptions options, LicenceRecord licence, bool active) =>
        licence.ConnectivityPaid
        || (active && options.Connectivity.Included && licence.HasBasePlan)
        || (active && HeldPackages(options, licence).Any(p => p.IncludesConnectivity));

    /// <summary>The package a request names, case-insensitively.</summary>
    public static PackageOptions? FindPackage(BillingOptions options, string? id) =>
        options.Packages.FirstOrDefault(p => Same(p.Id, id));

    private static bool Lists(IEnumerable<string> keys, FeatureKey key) =>
        keys.Any(k => string.Equals(k, key.Value, StringComparison.Ordinal));

    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
