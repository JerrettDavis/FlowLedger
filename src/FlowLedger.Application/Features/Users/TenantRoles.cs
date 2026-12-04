namespace FlowLedger.Application.Features.Users;

/// <summary>
/// What a login may do inside its tenant (#353). Ordered: a higher value includes everything below it.
/// Viewer reads, Member also writes the ledger, Admin also manages integrations, setup, invites and rules, Owner also controls the account itself
/// (export, deletion, billing, roles, ownership). The values are never persisted as numbers (see <see cref="TenantRoles.ToWire"/>).
/// </summary>
internal enum TenantRole
{
    Viewer = 1,
    Member = 2,
    Admin = 3,
    Owner = 4,
}

/// <summary>
/// <c>Tenancy:Roles:Enabled</c> (#353), default false. Off: roles are stored but never enforced and every login that joins a tenant becomes an Owner,
/// so behaviour is exactly what it was before roles existed (any linked login can do anything). On: the role policies decide what each login may do.
/// </summary>
internal sealed record TenantRolesOptions(bool Enabled)
{
    public const string EnabledKey = "Tenancy:Roles:Enabled";
}

internal static class TenantRoles
{
    public static bool AtLeast(this TenantRole actual, TenantRole required) => actual >= required;

    public static string ToWire(this TenantRole role) => role switch
    {
        TenantRole.Viewer => "viewer",
        TenantRole.Member => "member",
        TenantRole.Admin => "admin",
        TenantRole.Owner => "owner",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    public static bool TryParse(string? value, out TenantRole role)
    {
        role = default;
        return value is { Length: > 0 } && Enum.TryParse(value.Trim(), ignoreCase: true, out role) && Enum.IsDefined(role);
    }
}

/// <summary>A login in a tenant together with its role.</summary>
internal sealed record RoleLogin(Guid UserId, string Issuer, string Subject, string? Email, string? DisplayName, DateTimeOffset LastLoginUtc, TenantRole Role);

internal enum SetRoleOutcome { Changed, Unchanged, NotFound, LastOwner }

internal enum TransferOutcome { Transferred, NotFound, NotOwner, SameLogin }

/// <summary>
/// Per-login roles in the user directory (#353). Kept apart from <see cref="IUserDirectory"/> so the public surface is unchanged. Every mutation
/// runs under the directory's provisioning lock; a tenant can never be left without an Owner (when roles are enabled).
/// </summary>
internal interface ITenantRoleDirectory
{
    /// <summary>The login's role in the tenant, or null when the login does not belong to that tenant.</summary>
    Task<TenantRole?> GetRoleAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<RoleLogin>> ListLoginsAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Like <see cref="IUserDirectory.CreateLinkCodeAsync"/> but the login that redeems it gets <paramref name="role"/> (when roles are enabled).</summary>
    Task<LinkCode> CreateLinkCodeAsync(Guid tenantId, TenantRole role, CancellationToken ct = default);

    Task<SetRoleOutcome> SetRoleAsync(Guid tenantId, Guid userId, TenantRole role, CancellationToken ct = default);

    /// <summary>Makes <paramref name="toUserId"/> an Owner and demotes <paramref name="fromUserId"/> (which must be an Owner) to Admin, atomically.</summary>
    Task<TransferOutcome> TransferOwnershipAsync(Guid tenantId, Guid fromUserId, Guid toUserId, CancellationToken ct = default);
}
