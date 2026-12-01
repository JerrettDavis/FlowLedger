using FlowLedger.Application.Features.Tax;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Persistence.Repositories;

/// <summary>Per-tenant tax profile through EF. The tenant id must be the current tenant, otherwise the call fails loudly.</summary>
internal sealed class EfTaxProfileStore(FlowLedgerDbContext db, ITenantContext tenant) : ITaxProfileStore
{
    private void Guard(Guid tenantId)
    {
        if (tenantId != tenant.TenantId)
        {
            throw new InvalidOperationException("The tax profile can only be accessed for the current tenant.");
        }
    }

    public async Task<TaxProfile?> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        Guard(tenantId);
        var row = await db.TaxProfiles.AsNoTracking().SingleOrDefaultAsync(ct);
        return row is null || !Enum.TryParse<FilingStatus>(row.FilingStatus, out var status)
            ? null
            : new TaxProfile(status, row.StateRatePercent, row.QualifyingChildren, row.Age65Count, row.PriorYearTotalTax, row.DependentCareExpenses, row.PriorYearAgi,
                row.ExpectedWages, row.ExpectedPreTaxRetirement, row.ExpectedSelfEmploymentProfit, row.ExpectedOtherIncome, row.ExpectedFederalWithholding);
    }

    public async Task SaveAsync(Guid tenantId, TaxProfile profile, CancellationToken ct = default)
    {
        Guard(tenantId);
        var row = await db.TaxProfiles.SingleOrDefaultAsync(ct);
        if (row is null)
        {
            row = TaxProfileRecord.Create(tenantId);
            db.TaxProfiles.Add(row);
        }

        row.Set(profile.FilingStatus.ToString(), profile.StateRatePercent, profile.QualifyingChildren, profile.Age65Count, profile.PriorYearTotalTax, profile.DependentCareExpenses, profile.PriorYearAgi,
            profile.ExpectedWages, profile.ExpectedPreTaxRetirement, profile.ExpectedSelfEmploymentProfit, profile.ExpectedOtherIncome, profile.ExpectedFederalWithholding);
        await db.SaveChangesAsync(ct);
    }
}
