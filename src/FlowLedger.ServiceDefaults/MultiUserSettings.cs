using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowLedger.ServiceDefaults;

/// <summary>Who may create a new tenant by signing in through OIDC (<c>Auth:SignUp:Mode</c>).</summary>
public enum SignUpMode
{
    /// <summary>Any identity the IdP authenticates gets its own tenant (the pre-#145 behaviour; only reachable via the explicit legacy flag).</summary>
    Open,

    /// <summary>Only logins on the configured allowlist (<c>Auth:Oidc:AllowedEmails</c> / <c>AllowedEmailDomains</c>) get a new tenant. Existing logins keep working.</summary>
    InviteOnly,

    /// <summary>Nobody gets a new tenant. Existing logins and the configured household owner keep working; link codes still add logins to a tenant.</summary>
    Closed,
}

/// <summary>
/// Shared (Api, Web) reading and startup validation of the multi-user security switches (#135, #145, #159).
/// </summary>
public static partial class MultiUserSettings
{
    public const string SignUpModeKey = "Auth:SignUp:Mode";
    public const string SignUpLegacyOpenKey = "Auth:SignUp:LegacyOpen";
    public const string LegacyEmailTrustKey = "Auth:SignUp:LegacyEmailTrust";
    public const string RequireLegacyOwnerIssuerKey = "Auth:SignUp:RequireLegacyOwnerIssuer";
    public const string RequireSignedTenantKey = "Api:RequireSignedTenant";
    public const string TenantSigningKeyKey = "Api:TenantSigningKey";
    public const string AllowWellKnownTenantKey = "Tenancy:AllowWellKnownLegacyTenantId";
    public const string SessionAbsoluteMaxDaysKey = "Auth:Session:AbsoluteMaxDays";
    public const string SessionLegacyCookieNameKey = "Auth:Session:LegacyCookieName";

    /// <summary>The tenant id every FlowLedger install used before #135; public knowledge, so not a secret.</summary>
    public static readonly Guid WellKnownTenantId = new("00000000-0000-0000-0000-000000000001");

    public const int MinSigningKeyLength = 32;

    /// <summary>A boolean setting; unset or blank (compose passes unset variables through as empty strings) means <paramref name="fallback"/>, never an exception.</summary>
    public static bool Flag(IConfiguration cfg, string key, bool fallback = false) =>
        bool.TryParse(cfg[key], out var value) ? value : fallback;

    /// <summary>An integer setting; unset, blank or not a number means <paramref name="fallback"/>.</summary>
    public static int Int(IConfiguration cfg, string key, int fallback) =>
        int.TryParse(cfg[key], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    /// <summary>True when OIDC sign-in is configured (mirrors <c>OidcOptions.Enabled</c>).</summary>
    public static bool OidcEnabled(IConfiguration cfg) =>
        !string.IsNullOrWhiteSpace(cfg["Auth:Oidc:Authority"]) && !string.IsNullOrWhiteSpace(cfg["Auth:Oidc:ClientId"]);

    /// <summary>
    /// True when users sign in at all: the OIDC provider is configured OR FlowLedger's own sign-up (<c>Signup:Mode</c> not Closed) is on. Anything that
    /// protects a multi-user deployment (signed tenant assertion, household-tenant checks) keys off this, not off OIDC alone, so local-only installs
    /// get the same guarantees. With <c>Signup:Mode</c> unset it equals <see cref="OidcEnabled"/>.
    /// </summary>
    public static bool SignInEnabled(IConfiguration cfg) => OidcEnabled(cfg) || PublicSignup.Enabled(cfg);

    /// <summary>
    /// True when a stranger can create an account here: FlowLedger's own sign-up (<c>Signup:Mode</c> not Closed) or OIDC tenant creation
    /// (<c>Auth:SignUp:Mode</c> admitting new tenants). Closed by default. The legal pages and their links key off this (#316).
    /// </summary>
    public static bool SignUpAvailable(IConfiguration cfg) =>
        PublicSignup.Enabled(cfg) || (OidcEnabled(cfg) && AllowsNewTenants(ResolveSignUpMode(cfg), HasAllowlist(cfg)));

    public static bool HasAllowlist(IConfiguration cfg) =>
        Values(cfg, "Auth:Oidc:AllowedEmails").Any() || Values(cfg, "Auth:Oidc:AllowedEmailDomains").Any();

    private static IEnumerable<string> Values(IConfiguration cfg, string key)
    {
        var section = cfg.GetSection(key);
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            yield return section.Value;
        }

        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
            {
                yield return child.Value;
            }
        }
    }

    /// <summary>
    /// The effective sign-up mode. An explicit <c>Auth:SignUp:Mode</c> wins; otherwise <c>Auth:SignUp:LegacyOpen=true</c> keeps the old open
    /// sign-up; otherwise the secure default <see cref="SignUpMode.InviteOnly"/> (which, with no allowlist, admits nobody new).
    /// </summary>
    public static SignUpMode ResolveSignUpMode(IConfiguration cfg)
    {
        var raw = cfg[SignUpModeKey];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (Enum.TryParse<SignUpMode>(raw.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode))
            {
                return mode;
            }

            throw new InvalidOperationException($"{SignUpModeKey}='{raw}' is not valid. Use Open, InviteOnly or Closed.");
        }

        return Flag(cfg, SignUpLegacyOpenKey) ? SignUpMode.Open : SignUpMode.InviteOnly;
    }

    /// <summary>
    /// Whether the mode lets a login with no account yet create a tenant. For <see cref="SignUpMode.InviteOnly"/> the caller has already
    /// enforced the allowlist, so reaching here with a non-empty list means the login is invited.
    /// </summary>
    public static bool AllowsNewTenants(SignUpMode mode, bool allowlistConfigured) => mode switch
    {
        SignUpMode.Open => true,
        SignUpMode.InviteOnly => allowlistConfigured,
        _ => false,
    };

    /// <summary>
    /// Whether the API must refuse any request without a valid <c>X-Tenant-Sig</c>. Always true when sign-in is enabled outside Development (#271:
    /// the shared API key is then used on behalf of many tenants, and <c>Api:RequireSignedTenant=false</c> is refused at startup); otherwise only
    /// an explicit <c>Api:RequireSignedTenant=true</c> turns it on, so single-household, anonymous, Development and CI hosts are unchanged.
    /// </summary>
    public static bool RequireSignedTenant(IConfiguration cfg, IHostEnvironment env) =>
        MultiUserOutsideDevelopment(cfg, env)
        || (bool.TryParse(cfg[RequireSignedTenantKey], out var explicitValue) && explicitValue);

    /// <summary>True when users sign in (OIDC or FlowLedger sign-up, ADR 0022) and the host is not Development: the mode in which other people's tenants share this API (#271).</summary>
    public static bool MultiUserOutsideDevelopment(IConfiguration cfg, IHostEnvironment env) => !env.IsDevelopment() && SignInEnabled(cfg);

    /// <summary>Effective household tenant id as configured (same precedence as <c>TenancySettings.Legacy</c>).</summary>
    public static Guid ConfiguredLegacyTenant(IConfiguration cfg)
    {
        foreach (var key in new[] { "Tenancy:LegacyTenantId", "Api:TenantId", "Worker:TenantId" })
        {
            if (Guid.TryParse(cfg[key], out var id) && id != Guid.Empty)
            {
                return id;
            }
        }

        return WellKnownTenantId;
    }

    /// <summary>True when some household tenant id is configured (any of the three keys holds a non-empty GUID).</summary>
    public static bool HasConfiguredLegacyTenant(IConfiguration cfg) =>
        LegacyTenantKeys.Any(key => Guid.TryParse(cfg[key], out var id) && id != Guid.Empty);

    private static readonly string[] LegacyTenantKeys = ["Tenancy:LegacyTenantId", "Api:TenantId", "Worker:TenantId"];

    /// <summary>Throws (or warns) for every unsafe multi-user combination. Call once at startup of Api and Web, after the logger exists.</summary>
    public static void Validate(IConfiguration cfg, IHostEnvironment env, ILogger logger)
    {
        // An explicit Api:RequireSignedTenant=true without a key must fail even when this host does not know OIDC is on.
        ValidateSigning(cfg, env, logger);
        if (!SignInEnabled(cfg))
        {
            return;
        }

        if (OidcEnabled(cfg))
        {
            ValidateSignUp(cfg, env, logger);
        }

        // ADR 0022: with FlowLedger's own sign-up on, several issuers feed one account table, and social providers (Facebook, Microsoft, X) hand out
        // emails nobody verified. Trusting an unverified email would let any of them join another person's tenant by claiming their address.
        if (PublicSignup.Enabled(cfg) && Flag(cfg, "Tenancy:TrustUnverifiedEmail"))
        {
            throw new InvalidOperationException(
                "Tenancy:TrustUnverifiedEmail=true cannot be combined with Signup:Mode=Invite/Open: social providers return emails they did not verify, " +
                "so an unverified email must never decide which tenant a login joins. Remove Tenancy:TrustUnverifiedEmail (it is only safe with one identity provider you administer).");
        }

        ValidateHouseholdTenant(cfg, env, logger);
        ValidateLegacyOwnerIssuer(cfg, logger);
    }

    /// <summary>
    /// #313: once other people can sign up, a household owner matched by email or subject alone can be claimed by any issuer that returns that value.
    /// Warns when the owner is configured but <c>Tenancy:LegacyOwnerIssuer</c> is not pinned; <see cref="RequireLegacyOwnerIssuerKey"/>=true turns the warning into a startup error.
    /// </summary>
    public static void ValidateLegacyOwnerIssuer(IConfiguration cfg, ILogger logger)
    {
        var ownerConfigured = !string.IsNullOrWhiteSpace(cfg["Tenancy:LegacyOwnerEmail"]) || !string.IsNullOrWhiteSpace(cfg["Tenancy:LegacyOwnerSubject"]);
        var signUpOn = SignUpAvailable(cfg);
        if (!ownerConfigured || !signUpOn || !string.IsNullOrWhiteSpace(cfg["Tenancy:LegacyOwnerIssuer"]))
        {
            return;
        }

        if (Flag(cfg, RequireLegacyOwnerIssuerKey))
        {
            throw new InvalidOperationException(
                $"Sign-up is enabled and the household owner is configured without Tenancy:LegacyOwnerIssuer, and {RequireLegacyOwnerIssuerKey}=true. " +
                "Pin the owner's identity provider with Tenancy:LegacyOwnerIssuer (the issuer URL, or flowledger-local for a local account).");
        }

        LogUnpinnedOwnerIssuer(logger);
    }

    public static void ValidateSignUp(IConfiguration cfg, IHostEnvironment env, ILogger logger)
    {
        var mode = ResolveSignUpMode(cfg);
        var allowlist = HasAllowlist(cfg);
        switch (mode)
        {
            case SignUpMode.Open:
                LogOpenSignUp(logger);
                break;
            case SignUpMode.InviteOnly when !allowlist:
                LogNobodyCanSignUp(logger);
                break;
        }

        var trustUnverified = Flag(cfg, "Tenancy:TrustUnverifiedEmail");
        if (trustUnverified)
        {
            LogTrustUnverifiedEmail(logger);
        }

        if (!env.IsDevelopment() && trustUnverified && Flag(cfg, "Tenancy:AutoLinkVerifiedEmail")
            && string.IsNullOrWhiteSpace(cfg["Tenancy:LegacyOwnerIssuer"]) && !Flag(cfg, LegacyEmailTrustKey))
        {
            throw new InvalidOperationException(
                "Tenancy:TrustUnverifiedEmail=true together with Tenancy:AutoLinkVerifiedEmail=true lets anyone who can set an arbitrary email at the " +
                "identity provider take over an existing tenant. Pin the issuer with Tenancy:LegacyOwnerIssuer, drop one of the two options, " +
                $"or accept the risk explicitly with {LegacyEmailTrustKey}=true (a self-hosted IdP you fully administer).");
        }
    }

    public static void ValidateSigning(IConfiguration cfg, IHostEnvironment env, ILogger logger)
    {
        // #271: with sign-in on outside Development there is no opt-out. The shared API key is then used on behalf of every tenant, so an unsigned
        // tenant header would let anyone holding it read or change any tenant's data.
        if (MultiUserOutsideDevelopment(cfg, env) && bool.TryParse(cfg[RequireSignedTenantKey], out var optOut) && !optOut)
        {
            throw new InvalidOperationException(
                $"{RequireSignedTenantKey}=false is not allowed while sign-in is enabled outside Development: the shared API key acts on behalf of every tenant, " +
                $"and without a signed tenant assertion anyone holding it can read or change any tenant's data. Remove {RequireSignedTenantKey}=false and set " +
                $"{TenantSigningKeyKey} (same value on api and web, at least {MinSigningKeyLength} characters, different from Api:Key; `openssl rand -hex 32`).");
        }

        var key = cfg[TenantSigningKeyKey];
        if (RequireSignedTenant(cfg, env)
            && (string.IsNullOrEmpty(key) || key.Length < MinSigningKeyLength
                || string.Equals(key, cfg["Api:Key"], StringComparison.Ordinal) || string.Equals(key, cfg["Api:PreviousKey"], StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "A signed tenant assertion is required (sign-in is enabled, so the shared API key acts on behalf of many tenants, or Api:RequireSignedTenant=true). " +
                $"Set {TenantSigningKeyKey} (env Api__TenantSigningKey, same value on api and web, at least {MinSigningKeyLength} characters, different from Api:Key; " +
                $"`openssl rand -hex 32`). {RequireSignedTenantKey}=false is not accepted while sign-in is enabled outside Development.");
        }
    }

    public static void ValidateHouseholdTenant(IConfiguration cfg, IHostEnvironment env, ILogger logger)
    {
        // Unset is decided later by the API once the database is reachable (#135): a new install generates a random id, an existing one that holds
        // data under the constant is refused there unless allowed. Only an id configured AS the constant is judged here.
        if (env.IsDevelopment() || !HasConfiguredLegacyTenant(cfg) || ConfiguredLegacyTenant(cfg) != WellKnownTenantId)
        {
            return;
        }

        if (!Flag(cfg, AllowWellKnownTenantKey))
        {
            throw new InvalidOperationException(
                $"OIDC sign-in is enabled and the household tenant id is the well-known constant {WellKnownTenantId}, which anyone holding the API key can name. " +
                "For a new install set Api__TenantId (compose: API__TENANTID) to a random GUID before the first sign-in. An existing install whose data lives under " +
                $"the well-known id must keep it and say so explicitly with {AllowWellKnownTenantKey}=true (compose: TENANCY__ALLOWWELLKNOWNLEGACYTENANTID=true); changing the id would hide the existing data.");
        }

        LogWellKnownTenant(logger);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Auth:SignUp is Open (legacy compatibility): every identity the IdP authenticates is given its own tenant. Set Auth:SignUp:Mode=InviteOnly with an allowlist, or Closed, unless the IdP itself restricts who can sign in.")]
    private static partial void LogOpenSignUp(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Auth:SignUp is InviteOnly but no allowlist (Auth:Oidc:AllowedEmails / AllowedEmailDomains) is configured: no NEW login can sign up. Existing logins and the configured household owner still sign in.")]
    private static partial void LogNobodyCanSignUp(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Tenancy:TrustUnverifiedEmail=true: an email the IdP did not verify is trusted. Safe only for a self-hosted IdP you administer; otherwise a user who can set an arbitrary email can be merged into another user's tenant.")]
    private static partial void LogTrustUnverifiedEmail(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Sign-up is enabled but Tenancy:LegacyOwnerIssuer is not pinned: the household owner is matched by email/subject alone, so any identity provider that returns that value can claim the household tenant. Pin the issuer, or set Auth:SignUp:RequireLegacyOwnerIssuer=true to refuse startup until you do.")]
    private static partial void LogUnpinnedOwnerIssuer(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Tenancy:AllowWellKnownLegacyTenantId=true: the household tenant uses the publicly known id. Anyone holding the API key can act as the household owner; consider migrating to a random tenant id.")]
    private static partial void LogWellKnownTenant(ILogger logger);
}
