using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace FlowLedger.Identity;

/// <summary>The identity store: its own schema, its own connection string (<c>ConnectionStrings:identity</c>), never the ledger database (ADR 0022/0023).</summary>
internal sealed class IdentityStoreDbContext(DbContextOptions<IdentityStoreDbContext> options)
    : IdentityUserContext<ApplicationUser, Guid>(options)
{
    public DbSet<EmailOutboxMessage> EmailOutbox => Set<EmailOutboxMessage>();

    public DbSet<ThrottleHit> ThrottleHits => Set<ThrottleHit>();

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
        builder.Entity<ThrottleHit>(b =>
        {
            b.ToTable("signup_throttle_hits");
            b.HasKey(h => h.Id);
            b.Property(h => h.Key).HasMaxLength(70).IsRequired();
            b.HasIndex(h => new { h.Key, h.At });
            b.HasIndex(h => h.At);
        });
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        // Mapped by hand instead of through Identity's schema version 3: that version also rewrites the key columns of the existing tables, and it is read
        // from the application services, so design time (migrations) and run time would disagree about the model.
        builder.Entity<IdentityUserPasskey<Guid>>(b =>
        {
            b.ToTable("user_passkeys");
            b.HasKey(p => p.CredentialId);
            b.Property(p => p.CredentialId).HasMaxLength(1024); // WebAuthn: at most 1023 bytes
            // One jsonb column holding Identity's passkey data, written by a converter instead of Identity's own JSON-column mapping, so it round-trips on
            // every provider (the in-memory one the tests use cannot materialise owned JSON types).
            b.Property(p => p.Data)
                .HasColumnName("data")
                .HasColumnType("jsonb")
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<IdentityPasskeyData>(v, (JsonSerializerOptions?)null)!,
                    new ValueComparer<IdentityPasskeyData>(
                        (x, y) => JsonSerializer.Serialize(x, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(y, (JsonSerializerOptions?)null),
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null).GetHashCode(StringComparison.Ordinal),
                        v => JsonSerializer.Deserialize<IdentityPasskeyData>(JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null)!));
            b.HasOne<ApplicationUser>().WithMany().HasForeignKey(p => p.UserId).IsRequired();
        });
    }
}
