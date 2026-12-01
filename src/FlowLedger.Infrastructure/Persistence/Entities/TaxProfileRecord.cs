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
    public DateTimeOffset UpdatedUtc { get; private set; }

    private TaxProfileRecord() { }

    public static TaxProfileRecord Create(Guid tenantId) => new() { TenantId = tenantId };

    public void Set(string filingStatus, decimal stateRatePercent, int qualifyingChildren, int age65Count, decimal? priorYearTotalTax)
    {
        FilingStatus = filingStatus;
        StateRatePercent = stateRatePercent;
        QualifyingChildren = qualifyingChildren;
        Age65Count = age65Count;
        PriorYearTotalTax = priorYearTotalTax;
        UpdatedUtc = DateTimeOffset.UtcNow;
    }
}
