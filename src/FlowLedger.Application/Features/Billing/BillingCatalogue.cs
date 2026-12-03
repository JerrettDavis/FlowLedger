namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// The sellable catalogue read from <see cref="BillingOptions"/>: which processor Price ids make up a checkout, and what a Price id seen on
/// a subscription means. Prices and ids are configuration; this class holds no constants.
/// </summary>
internal sealed class BillingCatalogue(BillingOptions options)
{
    /// <summary>
    /// The lines for a subscription: the base plan (unless a standalone package replaces it or <paramref name="includeBasePlan"/> is false), the chosen
    /// packages and add-ons, and connectivity unless something already includes it.
    /// </summary>
    /// <exception cref="ArgumentException">An add-on or package id that is not in the catalogue, or a selection that is empty or not sellable.</exception>
    public IReadOnlyList<CheckoutLine> BuildCheckout(
        IEnumerable<string>? addOnIds, bool includeConnectivity, IEnumerable<string>? packageIds = null, bool includeBasePlan = true) =>
        TryBuildCheckout(addOnIds, includeConnectivity, out var lines, out var error, packageIds, includeBasePlan)
            ? lines
            : throw new ArgumentException(error, nameof(addOnIds));

    /// <summary>Like <see cref="BuildCheckout"/> but reports a bad selection as <paramref name="error"/> instead of throwing.</summary>
    public bool TryBuildCheckout(
        IEnumerable<string>? addOnIds,
        bool includeConnectivity,
        out IReadOnlyList<CheckoutLine> lines,
        out string? error,
        IEnumerable<string>? packageIds = null,
        bool includeBasePlan = true)
    {
        lines = [];
        var packages = new List<PackageOptions>();
        foreach (var id in (packageIds ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (EntitlementGrants.FindPackage(options, id) is not { } package)
            {
                error = $"Unknown package '{id}'.";
                return false;
            }

            packages.Add(package);
        }

        // A standalone package is bought instead of the base plan; a package that extends the base plan needs it.
        var withBase = packages.Any(p => !p.Standalone) || (includeBasePlan && !packages.Any(p => p.Standalone));
        var built = new List<CheckoutLine>();
        if (withBase)
        {
            built.Add(new CheckoutLine(Required(options.BasePlan.PriceId, "Billing:BasePlan:PriceId"), 1));
        }

        foreach (var package in packages)
        {
            built.Add(new CheckoutLine(Required(package.PriceId, $"Billing:Packages:{package.Id}:PriceId"), 1));
        }

        var included = packages.SelectMany(p => p.IncludesAddOns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in (addOnIds ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (options.AddOns.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } addOn)
            {
                error = $"Unknown add-on '{id}'.";
                return false;
            }

            if (!included.Contains(id))
            {
                built.Add(new CheckoutLine(Required(addOn.PriceId, $"Billing:AddOns:{addOn.Id}:PriceId"), 1));
            }
        }

        if (includeConnectivity && !ConnectivityAlreadyIncluded(withBase, packages))
        {
            if (!withBase && !options.Connectivity.Standalone)
            {
                error = "Connectivity is not sold on its own; add the base plan.";
                return false;
            }

            built.Add(new CheckoutLine(Required(options.Connectivity.PriceId, "Billing:Connectivity:PriceId"), 1));
        }

        if (built.Count == 0)
        {
            error = "Choose at least one plan, package, add-on or connectivity.";
            return false;
        }

        lines = built;
        error = null;
        return true;
    }

    private bool ConnectivityAlreadyIncluded(bool withBase, List<PackageOptions> packages) =>
        (withBase && options.Connectivity.Included) || packages.Any(p => p.IncludesConnectivity);

    /// <summary>What the Price ids on a subscription or invoice grant. Ids that are not in the catalogue (other products on the account) are ignored.</summary>
    public PriceClassification Classify(IEnumerable<string> priceIds)
    {
        var addOns = new List<string>();
        var packages = new List<string>();
        var connectivity = false;
        var basePlan = false;
        foreach (var price in priceIds)
        {
            if (Same(price, options.BasePlan.PriceId))
            {
                basePlan = true;
            }
            else if (Same(price, options.Connectivity.PriceId))
            {
                connectivity = true;
            }
            else if (options.Packages.FirstOrDefault(p => Same(price, p.PriceId)) is { Id: { } packageId })
            {
                packages.Add(packageId);
            }
            else if (options.AddOns.FirstOrDefault(a => Same(price, a.PriceId)) is { Id: { } id })
            {
                addOns.Add(id);
            }
        }

        return new PriceClassification(basePlan, [.. addOns.Distinct(StringComparer.OrdinalIgnoreCase)], connectivity)
        {
            PackageIds = [.. packages.Distinct(StringComparer.OrdinalIgnoreCase)],
        };
    }

    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.Ordinal);

    private static string Required(string? value, string path) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{path} is not configured.") : value.Trim();
}

/// <summary>The meaning of a set of Price ids: whether the base plan is on it, which add-ons and packages, and whether connectivity is billed.</summary>
internal sealed record PriceClassification(bool HasBasePlan, IReadOnlyList<string> AddOnIds, bool HasConnectivity)
{
    public IReadOnlyList<string> PackageIds { get; init; } = [];
}
