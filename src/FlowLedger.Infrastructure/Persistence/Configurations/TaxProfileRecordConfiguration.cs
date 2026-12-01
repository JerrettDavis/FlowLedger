using FlowLedger.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlowLedger.Infrastructure.Persistence.Configurations;

internal sealed class TaxProfileRecordConfiguration : IEntityTypeConfiguration<TaxProfileRecord>
{
    public void Configure(EntityTypeBuilder<TaxProfileRecord> builder)
    {
        builder.ToTable("tax_profiles");
        builder.HasKey(r => r.TenantId);
        builder.Property(r => r.TenantId).HasColumnName("tenant_id");
        builder.Property(r => r.FilingStatus).HasColumnName("filing_status").HasMaxLength(40).IsRequired();
        builder.Property(r => r.StateRatePercent).HasColumnName("state_rate_percent").HasPrecision(5, 2);
        builder.Property(r => r.QualifyingChildren).HasColumnName("qualifying_children");
        builder.Property(r => r.Age65Count).HasColumnName("age65_count");
        builder.Property(r => r.PriorYearTotalTax).HasColumnName("prior_year_total_tax").HasPrecision(18, 2);
        builder.Property(r => r.DependentCareExpenses).HasColumnName("dependent_care_expenses").HasPrecision(18, 2).HasDefaultValue(0m);
        builder.Property(r => r.PriorYearAgi).HasColumnName("prior_year_agi").HasPrecision(18, 2);
        builder.Property(r => r.ExpectedWages).HasColumnName("expected_wages").HasPrecision(18, 2);
        builder.Property(r => r.ExpectedPreTaxRetirement).HasColumnName("expected_pre_tax_retirement").HasPrecision(18, 2);
        builder.Property(r => r.ExpectedSelfEmploymentProfit).HasColumnName("expected_self_employment_profit").HasPrecision(18, 2);
        builder.Property(r => r.ExpectedOtherIncome).HasColumnName("expected_other_income").HasPrecision(18, 2);
        builder.Property(r => r.ExpectedFederalWithholding).HasColumnName("expected_federal_withholding").HasPrecision(18, 2);
        builder.Property(r => r.UpdatedUtc).HasColumnName("updated_utc").HasDefaultValueSql("now()");
    }
}
