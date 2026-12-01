namespace FlowLedger.Application.Features.Tax;

/// <summary>
/// The taxpayer details a person saves once in settings so the estimate does not ask every time. Deliberately minimal: no names,
/// no dates of birth, no SSNs, only what the tax figures need.
/// </summary>
internal sealed record TaxProfile(
    FilingStatus FilingStatus,
    decimal StateRatePercent,
    int QualifyingChildren,
    int Age65Count,                // how many of the taxpayer / spouse are 65 or older (0-2)
    decimal? PriorYearTotalTax,    // last year's total federal tax, for the prior-year safe harbor
    decimal DependentCareExpenses = 0, // typical annual child / dependent care cost, for the care credit
    decimal? PriorYearAgi = null,  // last year's adjusted gross income; over $150,000 the safe harbor is 110% of last year's tax
    decimal? ExpectedWages = null,                // gross W-2 wages for a year (before 401(k)); used when the request gives none, ahead of ledger deposits
    decimal? ExpectedPreTaxRetirement = null,     // 401(k) / HSA payroll deferrals for a year
    decimal? ExpectedSelfEmploymentProfit = null, // net business profit for a year
    decimal? ExpectedOtherIncome = null,          // interest and other ordinary income for a year
    decimal? ExpectedFederalWithholding = null)   // federal income tax your employers withhold over a full year; counted pro rata as paid
{
    public static TaxProfile Default { get; } = new(FilingStatus.Single, 0m, 0, 0, null);

    /// <summary>The first problem with the profile, as a field name and message, or null when it is valid.</summary>
    public (string Field, string Message)? Validate()
    {
        if (!Enum.IsDefined(FilingStatus))
        {
            return ("filingStatus", "Unknown filing status.");
        }

        if (StateRatePercent is < 0 or > 20)
        {
            return ("stateRatePercent", "State rate must be between 0 and 20 percent.");
        }

        if (QualifyingChildren is < 0 or > 20)
        {
            return ("qualifyingChildren", "Enter 0 to 20 children.");
        }

        if (Age65Count is < 0 or > 2)
        {
            return ("age65Count", "Enter 0, 1 or 2.");
        }

        if (PriorYearTotalTax is < 0 or > 100_000_000m)
        {
            return ("priorYearTotalTax", "Enter an amount between 0 and 100,000,000.");
        }

        if (PriorYearAgi is < -100_000_000m or > 100_000_000m)
        {
            return ("priorYearAgi", "Enter an amount within 100,000,000.");
        }

        foreach (var (field, value) in new (string, decimal?)[]
        {
            ("expectedWages", ExpectedWages), ("expectedPreTaxRetirement", ExpectedPreTaxRetirement),
            ("expectedOtherIncome", ExpectedOtherIncome), ("expectedFederalWithholding", ExpectedFederalWithholding),
        })
        {
            if (value is < 0 or > 100_000_000m)
            {
                return (field, "Enter an amount between 0 and 100,000,000.");
            }
        }

        if (ExpectedSelfEmploymentProfit is < -100_000_000m or > 100_000_000m)
        {
            return ("expectedSelfEmploymentProfit", "Enter an amount within 100,000,000.");
        }

        if (DependentCareExpenses is < 0 or > 1_000_000m)
        {
            return ("dependentCareExpenses", "Enter an amount between 0 and 1,000,000.");
        }

        return null;
    }
}

/// <summary>Per-tenant storage of the single <see cref="TaxProfile"/>.</summary>
internal interface ITaxProfileStore
{
    Task<TaxProfile?> GetAsync(Guid tenantId, CancellationToken ct = default);

    Task SaveAsync(Guid tenantId, TaxProfile profile, CancellationToken ct = default);
}
