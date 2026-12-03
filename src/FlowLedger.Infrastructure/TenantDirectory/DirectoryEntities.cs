namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Registry row of the directory store (ADR 0023 P2): <see cref="TenantRef"/> is a random 128-bit id that exists only here.
/// <see cref="LegacyTenantId"/> is the pre-split ledger tenant id, kept only so the population command is idempotent and the later
/// ledger re-key can map old to new; it is null for tenants created after the split.
/// </summary>
internal sealed class DirectoryTenantRecord
{
    public Guid TenantRef { get; set; }
    public Guid? LegacyTenantId { get; set; }
    public string Status { get; set; } = "active";
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>login (issuer + subject) to tenant_ref. Holds the identity data (email, name) that the ledger must never carry.</summary>
internal sealed class DirectoryLoginRecord
{
    public Guid Id { get; set; }
    public string Issuer { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public bool EmailVerified { get; set; }
    public Guid TenantRef { get; set; }
    public Guid? LegacyUserId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>One wrapped DEK version of a tenant, keyed by the ledger tenant id (what <c>ITenantKeyStore</c> callers use).</summary>
internal sealed class DirectoryTenantKeyRecord
{
    public Guid LedgerTenantId { get; set; }
    public int Version { get; set; }
    public string KekId { get; set; } = string.Empty;
    public byte[] WrappedBlob { get; set; } = [];
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>tenant to shard name. Default <see cref="DefaultShard"/>; routing is a later issue (#282).</summary>
internal sealed class DirectoryShardRecord
{
    public const string DefaultShard = "primary";

    public Guid TenantRef { get; set; }
    public string ShardName { get; set; } = DefaultShard;
    public DateTimeOffset AssignedUtc { get; set; }
}
