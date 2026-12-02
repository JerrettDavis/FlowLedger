using Microsoft.AspNetCore.Identity;

namespace FlowLedger.Identity;

/// <summary>
/// A local FlowLedger account. Lives only in the identity store (credentials and login records, never financial data). The user's
/// <see cref="IdentityUser{TKey}.Id"/> is a random GUID and is what flows to the ledger as the OIDC-style subject; the email never does.
/// </summary>
internal sealed class ApplicationUser : IdentityUser<Guid>
{
    public ApplicationUser()
    {
        Id = Guid.NewGuid();
    }

    public string? DisplayName { get; set; }
}
