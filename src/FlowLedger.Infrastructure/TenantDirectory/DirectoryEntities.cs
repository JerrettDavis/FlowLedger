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

    /// <summary>
    /// Ledger id re-key state (issue #315, <see cref="LedgerIdentity"/>): null = the ledger still uses <see cref="LegacyTenantId"/> (or the derived id for a tenant created
    /// after the split); <c>forward</c>/<c>back</c> = a re-key or rollback is in flight (fenced, resumable); <c>rekeyed</c> = the ledger uses the HMAC-derived id.
    /// </summary>
    public string? LedgerRekeyState { get; set; }

    /// <summary>The id the tenant's blind fingerprints were hashed with before the re-key (their HKDF salt). One way hashes cannot be recomputed, so the salt must follow the tenant. Null: the ledger id itself.</summary>
    public Guid? LedgerIndexSalt { get; set; }

    public DateTimeOffset? LedgerRekeyedUtc { get; set; }

    /// <summary>Account deletion (#316). <see cref="DeletionRequestedUtc"/> and <see cref="PurgeAfterUtc"/> are set only while <see cref="Status"/> is <see cref="StatusPendingDeletion"/> (the soft-delete grace period).</summary>
    public DateTimeOffset? DeletionRequestedUtc { get; set; }
    public DateTimeOffset? PurgeAfterUtc { get; set; }

    public const string StatusActive = "active";
    public const string StatusPendingDeletion = "pending_deletion";
    public const string StatusDeleted = "deleted";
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

/// <summary>tenant to shard name. Default <see cref="DefaultShard"/>; the shard router (ADR 0023 P5) reads it when <c>TenantProtection:Sharding</c> is on.</summary>
internal sealed class DirectoryShardRecord
{
    public const string DefaultShard = "primary";

    public Guid TenantRef { get; set; }
    public string ShardName { get; set; } = DefaultShard;
    public DateTimeOffset AssignedUtc { get; set; }
}

/// <summary>Stripe customer to tenant (ADR 0024 B2). The only way a webhook is attributed to a tenant. One customer per tenant.</summary>
internal sealed class DirectoryBillingCustomerRecord
{
    public string StripeCustomerId { get; set; } = string.Empty;
    public Guid TenantRef { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>
/// A processor subscription. <see cref="AddOnIds"/> and <see cref="Connectivity"/> are what its items grant (from the configured Price ids).
/// <see cref="LastEventCreated"/> orders out-of-order deliveries: an older event never overwrites newer state.
/// </summary>
internal sealed class DirectorySubscriptionRecord
{
    public string StripeSubscriptionId { get; set; } = string.Empty;
    public Guid TenantRef { get; set; }
    public string StripeCustomerId { get; set; } = string.Empty;
    public string Status { get; set; } = "incomplete";
    public string[] AddOnIds { get; set; } = [];
    public bool Connectivity { get; set; }

    /// <summary>True when the base plan is a line of this subscription. A connectivity-only, package-only or add-on-only subscription is paid time without it.</summary>
    public bool HasBasePlan { get; set; } = true;

    /// <summary>The configured <c>Billing:Packages</c> ids on this subscription.</summary>
    public string[] PackageIds { get; set; } = [];
    public DateTimeOffset? PeriodStart { get; set; }
    public DateTimeOffset? PeriodEnd { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public DateTimeOffset LastEventCreated { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>One paid interval <c>[PeriodStart, PeriodEnd)</c> of a subscription, from a paid invoice. These rows are the licence the B1 evaluator reads.</summary>
internal sealed class DirectoryLicenceRecord
{
    public Guid Id { get; set; }
    public Guid TenantRef { get; set; }
    public string StripeSubscriptionId { get; set; } = string.Empty;
    public DateTimeOffset PeriodStart { get; set; }
    public DateTimeOffset PeriodEnd { get; set; }
    public string SourceEventId { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>Idempotent webhook log keyed by the processor event id. A row exists only for events that were applied (or deliberately ignored) for a known customer.</summary>
internal sealed class DirectoryBillingEventRecord
{
    public string EventId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public Guid TenantRef { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public DateTimeOffset ReceivedUtc { get; set; }
}

/// <summary>
/// One tenant being an active user of one provider in one month (ADR 0024 B3): at least one provider sync succeeded in it. Keyed by
/// (tenant_ref, provider, month) so recording is idempotent. Carries no personal data: tenant_ref is the opaque directory reference.
/// </summary>
internal sealed class DirectoryUsageSnapshotRecord
{
    public Guid TenantRef { get; set; }
    public string Provider { get; set; } = string.Empty;

    /// <summary>The first day of the UTC month.</summary>
    public DateOnly Month { get; set; }

    public DateTimeOffset FirstActiveUtc { get; set; }
}

/// <summary>
/// The host allowlist (Invoice Ninja plugin foundation): one global decision per plugin and normalised host, applying to every tenant.
/// Carries no tenant reference; which tenants asked lives in the ledger (<c>integration_host_requests</c>). Official hosts come from the
/// plugin descriptor and never have a row.
/// </summary>
internal sealed class DirectoryIntegrationHostRecord
{
    public string PluginId { get; set; } = string.Empty;

    /// <summary>The normalised origin, <c>https://host[:port]</c>.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>A <c>HostStatus</c> name other than Official: Pending, Approved, Rejected or Revoked.</summary>
    public string Status { get; set; } = StatusPending;
    public string? Reason { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset? DecidedUtc { get; set; }

    /// <summary>The latest automated check as JSON (pass/fail flags and a fixed short detail; never a response body, header or token).</summary>
    public string? LastProbe { get; set; }
    public DateTimeOffset? ProbedUtc { get; set; }

    /// <summary>When a submitter claimed the right to probe (one probe in flight per host, across API processes); cleared when it records or fails.</summary>
    public DateTimeOffset? ProbeClaimedUtc { get; set; }

    public const string StatusPending = "Pending";
}

