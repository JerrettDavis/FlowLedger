using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Identity;

/// <summary>The identity store: its own schema, its own connection string (<c>ConnectionStrings:identity</c>), never the ledger database (ADR 0022/0023).</summary>
internal sealed class IdentityStoreDbContext(DbContextOptions<IdentityStoreDbContext> options)
    : IdentityUserContext<ApplicationUser, Guid>(options)
{
    public DbSet<EmailOutboxMessage> EmailOutbox => Set<EmailOutboxMessage>();

    public const string Schema = "identity";
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);
        builder.Entity<ApplicationUser>(b =>
        {
            b.ToTable("users");
            b.Property(u => u.DisplayName).HasMaxLength(200);
        });
        builder.Entity<EmailOutboxMessage>(b =>
        {
            b.ToTable("email_outbox");
            b.HasKey(m => m.Id);
            b.Property(m => m.Kind).HasMaxLength(40).IsRequired();
            b.Property(m => m.Payload).IsRequired();
            b.Property(m => m.LastError).HasMaxLength(200);
            b.Property(m => m.Version).IsConcurrencyToken();
            b.HasIndex(m => new { m.Status, m.NextAttemptAt });
        });
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
    }
}
