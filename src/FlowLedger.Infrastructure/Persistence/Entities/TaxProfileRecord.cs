namespace FlowLedger.Infrastructure.Persistence.Entities;

/// <summary>A tenant's saved tax profile (filing status, state rate, children, 65+ count, prior-year tax). One row per tenant; no identifiers.</summary>
internal sealed class TaxProfileRecord
{
    public Guid TenantId { get; private set; }
    public string FilingStatus { get; private set; } = string.Empty;
    public decimal StateRatePercent { get; private set; }
    public int QualifyingChildren { get; private set; }
    public int Age65Count { get; private set; }
    public decimal? PriorYearTotalTax { get; private set; }
    public decimal DependentCareExpenses { get; private set; }
    public decimal? PriorYearAgi { get; private set; }
    public decimal? ExpectedWages { get; private set; }
    public decimal? ExpectedPreTaxRetirement { get; private set; }
    public decimal? ExpectedSelfEmploymentProfit { get; private set; }
    public decimal? ExpectedOtherIncome { get; private set; }
    public decimal? ExpectedFederalWithholding { get; private set; }
    public DateTimeOffset UpdatedUtc { get; private set; }

    private TaxProfileRecord() { }

    public static TaxProfileRecord Create(Guid tenantId) => new() { TenantId = tenantId };

    public void Set(string filingStatus, decimal stateRatePercent, int qualifyingChildren, int age65Count, decimal? priorYearTotalTax,
        decimal dependentCareExpenses, decimal? priorYearAgi, decimal? expectedWages, decimal? expectedPreTaxRetirement,
        decimal? expectedSelfEmploymentProfit, decimal? expectedOtherIncome, decimal? expectedFederalWithholding)
    {
        FilingStatus = filingStatus;
        StateRatePercent = stateRatePercent;
        QualifyingChildren = qualifyingChildren;
        Age65Count = age65Count;
        PriorYearTotalTax = priorYearTotalTax;
        DependentCareExpenses = dependentCareExpenses;
        PriorYearAgi = priorYearAgi;
        ExpectedWages = expectedWages;
        ExpectedPreTaxRetirement = expectedPreTaxRetirement;
        ExpectedSelfEmploymentProfit = expectedSelfEmploymentProfit;
        ExpectedOtherIncome = expectedOtherIncome;
        ExpectedFederalWithholding = expectedFederalWithholding;
        UpdatedUtc = DateTimeOffset.UtcNow;
    }
}
