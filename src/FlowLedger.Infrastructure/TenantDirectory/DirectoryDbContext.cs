using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// The directory store (ADR 0023 P2): its own connection string (<c>ConnectionStrings:directory</c>), schema and migrations, never the
/// ledger's. Nothing here is tenant-filtered; it is host-wide by design and reached only through <see cref="DirectoryDb"/>.
/// </summary>
internal sealed class DirectoryDbContext(DbContextOptions<DirectoryDbContext> options) : DbContext(options)
{
    public const string Schema = "directory";
    public const string HistoryTable = "__EFMigrationsHistory";

    public DbSet<DirectoryTenantRecord> Tenants => Set<DirectoryTenantRecord>();
    public DbSet<DirectoryLoginRecord> Logins => Set<DirectoryLoginRecord>();
    public DbSet<DirectoryTenantKeyRecord> TenantKeys => Set<DirectoryTenantKeyRecord>();
    public DbSet<DirectoryShardRecord> Shards => Set<DirectoryShardRecord>();
    public DbSet<DirectoryBillingCustomerRecord> BillingCustomers => Set<DirectoryBillingCustomerRecord>();
    public DbSet<DirectorySubscriptionRecord> Subscriptions => Set<DirectorySubscriptionRecord>();
    public DbSet<DirectoryLicenceRecord> Licences => Set<DirectoryLicenceRecord>();
    public DbSet<DirectoryBillingEventRecord> BillingEvents => Set<DirectoryBillingEventRecord>();
    public DbSet<DirectoryUsageSnapshotRecord> UsageSnapshots => Set<DirectoryUsageSnapshotRecord>();
    public DbSet<DirectoryIntegrationHostRecord> IntegrationHosts => Set<DirectoryIntegrationHostRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<DirectoryTenantRecord>(b =>
        {
            b.ToTable("tenants");
            b.HasKey(r => r.TenantRef);
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref").ValueGeneratedNever();
            b.Property(r => r.LegacyTenantId).HasColumnName("legacy_tenant_id");
            b.Property(r => r.Status).HasColumnName("status").HasDefaultValue("active");
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
            b.Property(r => r.LedgerRekeyState).HasColumnName("ledger_rekey_state");
            b.Property(r => r.LedgerIndexSalt).HasColumnName("ledger_index_salt");
            b.Property(r => r.LedgerRekeyedUtc).HasColumnName("ledger_rekeyed_utc");
            b.Property(r => r.DeletionRequestedUtc).HasColumnName("deletion_requested_utc");
            b.Property(r => r.PurgeAfterUtc).HasColumnName("purge_after_utc");
            b.HasIndex(r => r.LegacyTenantId).IsUnique().HasDatabaseName("ux_directory_tenants_legacy");
        });

        modelBuilder.Entity<DirectoryLoginRecord>(b =>
        {
            b.ToTable("logins");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(r => r.Issuer).HasColumnName("issuer");
            b.Property(r => r.Subject).HasColumnName("subject");
            b.Property(r => r.Email).HasColumnName("email");
            b.Property(r => r.DisplayName).HasColumnName("display_name");
            b.Property(r => r.EmailVerified).HasColumnName("email_verified");
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.LegacyUserId).HasColumnName("legacy_user_id");
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
            b.HasIndex(r => new { r.Issuer, r.Subject }).IsUnique().HasDatabaseName("ux_directory_logins_issuer_subject");
            b.HasIndex(r => r.TenantRef).HasDatabaseName("ix_directory_logins_tenant");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DirectoryTenantKeyRecord>(b =>
        {
            b.ToTable("tenant_keys");
            b.HasKey(r => new { r.LedgerTenantId, r.Version });
            b.Property(r => r.LedgerTenantId).HasColumnName("ledger_tenant_id");
            b.Property(r => r.Version).HasColumnName("version");
            b.Property(r => r.KekId).HasColumnName("kek_id");
            b.Property(r => r.WrappedBlob).HasColumnName("wrapped_blob");
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
        });

        modelBuilder.Entity<DirectoryShardRecord>(b =>
        {
            b.ToTable("shards");
            b.HasKey(r => r.TenantRef);
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref").ValueGeneratedNever();
            b.Property(r => r.ShardName).HasColumnName("shard_name").HasDefaultValue(DirectoryShardRecord.DefaultShard);
            b.Property(r => r.AssignedUtc).HasColumnName("assigned_utc");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        // Billing (ADR 0024 B2): host-wide like everything here, never in the ledger.
        modelBuilder.Entity<DirectoryBillingCustomerRecord>(b =>
        {
            b.ToTable("billing_customers");
            b.HasKey(r => r.StripeCustomerId);
            b.Property(r => r.StripeCustomerId).HasColumnName("stripe_customer_id").ValueGeneratedNever();
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
            b.HasIndex(r => r.TenantRef).IsUnique().HasDatabaseName("ux_directory_billing_customers_tenant");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DirectorySubscriptionRecord>(b =>
        {
            b.ToTable("subscriptions");
            b.HasKey(r => r.StripeSubscriptionId);
            b.Property(r => r.StripeSubscriptionId).HasColumnName("stripe_subscription_id").ValueGeneratedNever();
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.StripeCustomerId).HasColumnName("stripe_customer_id");
            b.Property(r => r.Status).HasColumnName("status");
            b.Property(r => r.AddOnIds).HasColumnName("add_on_ids");
            b.Property(r => r.Connectivity).HasColumnName("connectivity");
            b.Property(r => r.HasBasePlan).HasColumnName("has_base_plan").HasDefaultValue(true);
            b.Property(r => r.PackageIds).HasColumnName("package_ids");
            b.Property(r => r.PeriodStart).HasColumnName("period_start");
            b.Property(r => r.PeriodEnd).HasColumnName("period_end");
            b.Property(r => r.EndedUtc).HasColumnName("ended_utc");
            b.Property(r => r.LastEventCreated).HasColumnName("last_event_created");
            b.Property(r => r.UpdatedUtc).HasColumnName("updated_utc");
            b.HasIndex(r => r.TenantRef).HasDatabaseName("ix_directory_subscriptions_tenant");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DirectoryLicenceRecord>(b =>
        {
            b.ToTable("licences");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.StripeSubscriptionId).HasColumnName("stripe_subscription_id");
            b.Property(r => r.PeriodStart).HasColumnName("period_start");
            b.Property(r => r.PeriodEnd).HasColumnName("period_end");
            b.Property(r => r.SourceEventId).HasColumnName("source_event_id");
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
            b.HasIndex(r => new { r.StripeSubscriptionId, r.PeriodStart }).IsUnique().HasDatabaseName("ux_directory_licences_subscription_start");
            b.HasIndex(r => r.TenantRef).HasDatabaseName("ix_directory_licences_tenant");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DirectoryBillingEventRecord>(b =>
        {
            b.ToTable("billing_events");
            b.HasKey(r => r.EventId);
            b.Property(r => r.EventId).HasColumnName("event_id").ValueGeneratedNever();
            b.Property(r => r.EventType).HasColumnName("event_type");
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.Outcome).HasColumnName("outcome");
            b.Property(r => r.ReceivedUtc).HasColumnName("received_utc");
            b.HasIndex(r => r.TenantRef).HasDatabaseName("ix_directory_billing_events_tenant");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        // Connectivity metering (ADR 0024 B3): one row per tenant, provider and month in which a provider sync succeeded. No personal data.
        modelBuilder.Entity<DirectoryUsageSnapshotRecord>(b =>
        {
            b.ToTable("usage_snapshots");
            b.HasKey(r => new { r.TenantRef, r.Provider, r.Month });
            b.Property(r => r.TenantRef).HasColumnName("tenant_ref");
            b.Property(r => r.Provider).HasColumnName("provider");
            b.Property(r => r.Month).HasColumnName("month");
            b.Property(r => r.FirstActiveUtc).HasColumnName("first_active_utc");
            b.HasIndex(r => r.Month).HasDatabaseName("ix_directory_usage_snapshots_month");
            b.HasOne<DirectoryTenantRecord>().WithMany().HasForeignKey(r => r.TenantRef).OnDelete(DeleteBehavior.Restrict);
        });

        // Plugin host allowlist: global per (plugin, host), deliberately without a tenant column. Tenant requests live in the ledger.
        modelBuilder.Entity<DirectoryIntegrationHostRecord>(b =>
        {
            b.ToTable("integration_hosts");
            b.HasKey(r => new { r.PluginId, r.Host });
            b.Property(r => r.PluginId).HasColumnName("plugin_id").HasMaxLength(40);
            b.Property(r => r.Host).HasColumnName("host").HasMaxLength(300);
            b.Property(r => r.Status).HasColumnName("status").HasMaxLength(20).HasDefaultValue(DirectoryIntegrationHostRecord.StatusPending);
            b.Property(r => r.Reason).HasColumnName("reason").HasMaxLength(500);
            b.Property(r => r.CreatedUtc).HasColumnName("created_utc");
            b.Property(r => r.DecidedUtc).HasColumnName("decided_utc");
            b.Property(r => r.LastProbe).HasColumnName("last_probe").HasMaxLength(1000);
            b.Property(r => r.ProbedUtc).HasColumnName("probed_utc");
            b.Property(r => r.ProbeClaimedUtc).HasColumnName("probe_claimed_utc");
            b.HasIndex(r => r.Status).HasDatabaseName("ix_directory_integration_hosts_status");
        });
    }
}

/// <summary>Creates short-lived <see cref="DirectoryDbContext"/> instances over one shared options object (its own pool, never the ledger's).</summary>
internal sealed class DirectoryDb
{
    private readonly DbContextOptions<DirectoryDbContext> _options;

    public DirectoryDb(string connectionString)
    {
        ConnectionString = connectionString;
        _options = Options(connectionString);
    }

    /// <summary>The directory database's connection string (the snapshot taken before a ledger id re-key reads it, issue #315).</summary>
    public string ConnectionString { get; }

    public DirectoryDbContext Create() => new(_options);

    internal static DbContextOptions<DirectoryDbContext> Options(string connectionString) =>
        new DbContextOptionsBuilder<DirectoryDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql
                .MigrationsHistoryTable(DirectoryDbContext.HistoryTable, DirectoryDbContext.Schema)
                .EnableRetryOnFailure(maxRetryCount: 5))
            .Options;
}

/// <summary>Design-time factory for <c>dotnet ef migrations add --context DirectoryDbContext</c>.</summary>
internal sealed class DirectoryDbContextFactory : IDesignTimeDbContextFactory<DirectoryDbContext>
{
    public DirectoryDbContext CreateDbContext(string[] args) => new(DirectoryDb.Options(
        Environment.GetEnvironmentVariable("FLOWLEDGER_DIRECTORY_DB")
            ?? "Host=localhost;Port=5432;Database=flowledger_directory;Username=postgres;Password=postgres"));
}
