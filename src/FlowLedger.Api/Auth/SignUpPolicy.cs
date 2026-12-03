using FlowLedger.ServiceDefaults;

namespace FlowLedger.Api.Auth;

/// <summary>
/// The API's own view of the sign-up policy (#145), read from the same <c>Auth:SignUp:*</c> / <c>Auth:Oidc:*</c> keys the Web app uses.
/// The Web app enforces the allowlist (it sees the verified email); the API enforces what it can on its own so that a caller who merely
/// holds the API key cannot mint tenants through <c>/api/users/resolve</c> while sign-up is closed, and gates billable provisioning (Quiltt).
/// When the API is not told that OIDC is on (<c>Auth:Oidc:Authority</c>/<c>ClientId</c> not set on the api service) it enforces nothing here,
/// unless FlowLedger's own sign-up (<c>Signup:Mode</c>, ADR 0022) is on, in which case Invite is enforced here too: a new tenant needs a VERIFIED email
/// on <c>Signup:AllowedEmails</c> / <c>Signup:AllowedEmailDomains</c> (the same list the Web app uses), and only Open admits everyone.
/// </summary>
public sealed record SignUpPolicy(
    bool OidcEnabled, SignUpMode Mode, bool AllowlistConfigured, bool AllowOpenSignupBillable = false,
    PublicSignupMode LocalSignup = PublicSignupMode.Closed, SignupInvites? Invites = null)
{
    public const string AllowOpenSignupBillableKey = "Quiltt:AllowOpenSignupTenants";

    public static SignUpPolicy From(IConfiguration cfg) =>
        new(MultiUserSettings.OidcEnabled(cfg), MultiUserSettings.ResolveSignUpMode(cfg), MultiUserSettings.HasAllowlist(cfg),
            MultiUserSettings.Flag(cfg, AllowOpenSignupBillableKey), PublicSignup.Resolve(cfg), PublicSignup.Invites(cfg));

    /// <summary>
    /// The pre-ADR-0022 decision: true when the API itself may let an unknown login create a tenant (the Web app's allowlist check still applies on top).
    /// With <c>Signup:Mode</c> on, the OIDC provider is only trusted when it is configured here and its own mode allows it; use
    /// <see cref="AllowsNewTenant"/> for a concrete login.
    /// </summary>
    public bool AllowsNewTenants => LocalSignup == PublicSignupMode.Closed
        ? !OidcEnabled || MultiUserSettings.AllowsNewTenants(Mode, AllowlistConfigured)
        : LocalSignup == PublicSignupMode.Open || (OidcEnabled && MultiUserSettings.AllowsNewTenants(Mode, AllowlistConfigured));

    /// <summary>
    /// Whether this login may create a tenant. Open admits anyone; Invite admits only a verified email on the invite list (or whatever the OIDC mode
    /// already admitted); Closed is the legacy decision.
    /// </summary>
    public bool AllowsNewTenant(string? email, bool emailVerified) =>
        AllowsNewTenants || (Invites ?? new SignupInvites([], [])).AllowsNewTenant(LocalSignup, email, emailVerified);

    /// <summary>
    /// True when a non-household tenant may NOT provision billable provider resources (Quiltt profiles): sign-up is Open, so a tenant may belong to
    /// a stranger the operator never invited, and <c>Quiltt:AllowOpenSignupTenants</c> was not set. InviteOnly/Closed tenants are all invited.
    /// </summary>
    public bool BlocksUninvitedBillableProvisioning => (OidcEnabled && Mode == SignUpMode.Open || LocalSignup == PublicSignupMode.Open) && !AllowOpenSignupBillable;
}
