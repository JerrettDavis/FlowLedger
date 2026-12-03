namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// The sellable catalogue read from <see cref="BillingOptions"/>: which processor Price ids make up a checkout, and what a Price id seen on
/// a subscription means. Prices and ids are configuration; this class holds no constants.
/// </summary>
internal sealed class BillingCatalogue(BillingOptions options)
{
    /// <summary>The lines for a subscription: always the base plan, the chosen add-ons, and connectivity unless it is included in the base plan.</summary>
    /// <exception cref="ArgumentException">An add-on id that is not in the catalogue.</exception>
    public IReadOnlyList<CheckoutLine> BuildCheckout(IEnumerable<string>? addOnIds, bool includeConnectivity) =>
        TryBuildCheckout(addOnIds, includeConnectivity, out var lines, out var error) ? lines : throw new ArgumentException(error, nameof(addOnIds));

    /// <summary>Like <see cref="BuildCheckout"/> but reports an unknown add-on as <paramref name="error"/> instead of throwing.</summary>
    public bool TryBuildCheckout(IEnumerable<string>? addOnIds, bool includeConnectivity, out IReadOnlyList<CheckoutLine> lines, out string? error)
    {
        var built = new List<CheckoutLine> { new(Required(options.BasePlan.PriceId, "Billing:BasePlan:PriceId"), 1) };
        foreach (var id in (addOnIds ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (options.AddOns.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } addOn)
            {
                lines = [];
                error = $"Unknown add-on '{id}'.";
                return false;
            }

            built.Add(new CheckoutLine(Required(addOn.PriceId, $"Billing:AddOns:{addOn.Id}:PriceId"), 1));
        }

        if (includeConnectivity && !options.Connectivity.Included)
        {
            built.Add(new CheckoutLine(Required(options.Connectivity.PriceId, "Billing:Connectivity:PriceId"), 1));
        }

        lines = built;
        error = null;
        return true;
    }

    /// <summary>What the Price ids on a subscription or invoice grant. Ids that are not in the catalogue (other products on the account) are ignored.</summary>
    public PriceClassification Classify(IEnumerable<string> priceIds)
    {
        var addOns = new List<string>();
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
            else if (options.AddOns.FirstOrDefault(a => Same(price, a.PriceId)) is { Id: { } id })
            {
                addOns.Add(id);
            }
        }

        return new PriceClassification(basePlan, [.. addOns.Distinct(StringComparer.OrdinalIgnoreCase)], connectivity);
    }

    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.Ordinal);

    private static string Required(string? value, string path) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{path} is not configured.") : value.Trim();
}

/// <summary>The meaning of a set of Price ids: whether the base plan is on it, which add-ons, and whether connectivity is billed.</summary>
internal sealed record PriceClassification(bool HasBasePlan, IReadOnlyList<string> AddOnIds, bool HasConnectivity);
