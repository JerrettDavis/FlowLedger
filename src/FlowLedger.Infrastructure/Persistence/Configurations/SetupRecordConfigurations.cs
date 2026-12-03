using FlowLedger.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlowLedger.Infrastructure.Persistence.Configurations;

internal sealed class SetupStepRecordConfiguration : IEntityTypeConfiguration<SetupStepRecord>
{
    public void Configure(EntityTypeBuilder<SetupStepRecord> builder)
    {
        builder.ToTable("setup_steps");
        builder.HasKey(r => r.StepId);
        builder.Property(r => r.StepId).HasColumnName("step_id").HasMaxLength(64);
        builder.Property(r => r.Status).HasColumnName("status").HasMaxLength(16);
        builder.Property(r => r.LastVerifiedUtc).HasColumnName("last_verified_utc");
        builder.Property(r => r.LastError).HasColumnName("last_error").HasMaxLength(600);
        builder.Property(r => r.UpdatedUtc).HasColumnName("updated_utc");
    }
}

internal sealed class SetupValueRecordConfiguration : IEntityTypeConfiguration<SetupValueRecord>
{
    public void Configure(EntityTypeBuilder<SetupValueRecord> builder)
    {
        builder.ToTable("setup_values");
        builder.HasKey(r => r.ConfigKey);
        builder.Property(r => r.ConfigKey).HasColumnName("config_key").HasMaxLength(200);
        builder.Property(r => r.StepId).HasColumnName("step_id").HasMaxLength(64);
        builder.Property(r => r.Value).HasColumnName("value");
        builder.Property(r => r.IsSecret).HasColumnName("is_secret");
        builder.Property(r => r.UpdatedUtc).HasColumnName("updated_utc");
        builder.HasIndex(r => r.StepId).HasDatabaseName("ix_setup_values_step");
    }
}
