namespace FlowLedger.Application.Features.Tax;

internal enum DeductionKind { None, MortgageInterest, PropertyTax, StateLocalIncomeTax, SalesTax, Charity, Medical, BusinessExpense }

/// <summary>A category (default or one the user created) that fed a deduction, with what was spent in it.</summary>
internal sealed record DeductionSource(string Kind, string CategoryPath, decimal Amount);

/// <param name="BusinessExpenses">Spend in "Business/..." or "Business Services/..." categories this year. Not applied automatically: the profit in a tax profile may already be net of it.</param>
internal sealed record DeductionEstimate(IReadOnlyList<DeductionSource> Sources, ItemizedCandidates Candidates, decimal BusinessExpenses = 0);

/// <summary>
/// Pure: maps spending categories to the itemized deductions they can support. Matching is by name so categories the user creates
/// ("Housing/Mortgage Interest", "Giving/Church") count the same as the defaults. Mortgage interest is only picked up from a category
/// that says so, because the default "Housing/Mortgage" holds principal and escrow too.
/// </summary>
internal static class DeductionEstimator
{
    private static readonly string[] MedicalLeaves = ["dentist", "doctor", "eyecare", "pharmacy", "hospital", "dental", "vision", "medical"];

    public static DeductionKind Classify(string categoryPath)
    {
        var path = categoryPath.Trim();
        if (path.Length == 0)
        {
            return DeductionKind.None;
        }

        var lower = path.ToLowerInvariant();
        var leaf = lower[(lower.LastIndexOf('/') + 1)..].Trim();

        if (lower.StartsWith("business/", StringComparison.Ordinal) || lower.StartsWith("business services/", StringComparison.Ordinal))
        {
            return DeductionKind.BusinessExpense;
        }

        if (lower.Contains("mortgage interest", StringComparison.Ordinal))
        {
            return DeductionKind.MortgageInterest;
        }

        if (lower.StartsWith("taxes", StringComparison.Ordinal))
        {
            return leaf switch
            {
                "property tax" => DeductionKind.PropertyTax,
                "state tax" or "local tax" => DeductionKind.StateLocalIncomeTax,
                "sales tax" => DeductionKind.SalesTax,
                _ => DeductionKind.None,
            };
        }

        if (leaf.Contains("charit", StringComparison.Ordinal) || leaf.Contains("donat", StringComparison.Ordinal) || lower.Contains("charit", StringComparison.Ordinal))
        {
            return DeductionKind.Charity;
        }

        if (lower.Contains("health", StringComparison.Ordinal) || lower.Contains("medical", StringComparison.Ordinal))
        {
            return MedicalLeaves.Any(m => leaf.Contains(m, StringComparison.Ordinal)) ? DeductionKind.Medical : DeductionKind.None;
        }

        return MedicalLeaves.Contains(leaf) ? DeductionKind.Medical : DeductionKind.None;
    }

    public static DeductionEstimate Estimate(IEnumerable<(string CategoryPath, decimal Amount)> debits)
    {
        var byKey = new Dictionary<(DeductionKind Kind, string Path), decimal>();
        foreach (var (path, amount) in debits)
        {
            var kind = Classify(path);
            if (kind == DeductionKind.None || amount <= 0)
            {
                continue;
            }

            byKey[(kind, path)] = byKey.GetValueOrDefault((kind, path)) + amount;
        }

        decimal Sum(DeductionKind k) => byKey.Where(e => e.Key.Kind == k).Sum(e => e.Value);

        // Sales tax is an alternative to income tax in the SALT line; count it only when no income tax was paid.
        var income = Sum(DeductionKind.StateLocalIncomeTax);
        var salt = Sum(DeductionKind.PropertyTax) + (income > 0 ? income : Sum(DeductionKind.SalesTax));

        var sources = byKey
            .Where(e => e.Key.Kind != DeductionKind.SalesTax || income == 0)
            .OrderBy(e => e.Key.Kind).ThenBy(e => e.Key.Path, StringComparer.OrdinalIgnoreCase)
            .Select(e => new DeductionSource(e.Key.Kind.ToString(), e.Key.Path, Math.Round(e.Value, 2, MidpointRounding.AwayFromZero)))
            .ToList();

        return new DeductionEstimate(
            sources,
            new ItemizedCandidates(Sum(DeductionKind.MortgageInterest), salt, Sum(DeductionKind.Charity), Sum(DeductionKind.Medical)),
            Math.Round(Sum(DeductionKind.BusinessExpense), 2, MidpointRounding.AwayFromZero));
    }
}
