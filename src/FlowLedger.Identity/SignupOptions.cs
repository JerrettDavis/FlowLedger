using FlowLedger.ServiceDefaults;

namespace FlowLedger.Identity;

/// <summary>Settings for FlowLedger's own sign-up and login (section <c>Signup</c>, ADR 0022). Everything defaults to off.</summary>
internal sealed class SignupOptions
{
    public const string SectionName = "Signup";

    /// <summary>Closed (default), Invite or Open. See <see cref="PublicSignupMode"/>.</summary>
    public PublicSignupMode Mode { get; set; } = PublicSignupMode.Closed;

    /// <summary>Invite mode: exact emails that may create a tenant.</summary>
    public string[] AllowedEmails { get; set; } = [];

    /// <summary>Invite mode: email domains (with or without a leading '@') that may create a tenant.</summary>
    public string[] AllowedEmailDomains { get; set; } = [];

    /// <summary>
    /// Public origin used in confirmation and reset links (for example <c>https://app.example.com</c>). Required outside Development: with
    /// <c>AllowedHosts=*</c> the request Host header is attacker-controlled, so links must never be built from it.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Check new passwords against the Have I Been Pwned range API (k-anonymity: only a 5 character hash prefix leaves the server).</summary>
    public bool BreachCheck { get; set; } = true;

    /// <summary>Limits on confirmation and reset emails per address and per client + address (<c>Signup:Throttle</c>).</summary>
    public EmailThrottleOptions Throttle { get; set; } = new();

    /// <summary>Human verification on the register and forgot-password forms (<c>Signup:Captcha</c>; off by default).</summary>
    public CaptchaOptions Captcha { get; set; } = new();

    /// <summary>Second factor for local accounts (<c>Signup:Mfa</c>; every switch off by default, #313).</summary>
    public MfaOptions Mfa { get; set; } = new();

    public bool Enabled => Mode != PublicSignupMode.Closed;

    /// <summary>
    /// Email domains (with or without a leading '@') that may not register, matched on the domain and its subdomains (#313: disposable-mail providers).
    /// Empty by default, so nothing is blocked. Applies to FlowLedger's own email sign-up; the answer to a blocked address is the normal "check your email".
    /// </summary>
    public string[] BlockedEmailDomains { get; set; } = [];

    /// <summary>True when the email's domain (or a parent domain) is on <see cref="BlockedEmailDomains"/>.</summary>
    public bool IsBlockedDomain(string? email)
    {
        var at = email?.LastIndexOf('@') ?? -1;
        if (at < 0 || at == email!.Length - 1)
        {
            return false;
        }

        var domain = email[(at + 1)..].Trim();
        return BlockedEmailDomains.Select(d => d?.Trim().TrimStart('@') ?? string.Empty).Where(d => d.Length > 0).Any(d =>
            domain.Equals(d, StringComparison.OrdinalIgnoreCase) || domain.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The invite list, shared with the API so both enforce the same one.</summary>
    public SignupInvites Invites => new(AllowedEmails, AllowedEmailDomains);

    /// <summary>True when a login with this email may be given a brand-new tenant.</summary>
    public bool AllowsNewTenant(string? email, bool emailVerified) => Invites.AllowsNewTenant(Mode, email, emailVerified);

    /// <summary>True when the email is on the invite list (exact address or domain).</summary>
    public bool IsInvited(string? email) => Invites.IsInvited(email);

    /// <summary>The public origin for emailed links, or null when not configured (or not an absolute http(s) URL).</summary>
    public Uri? PublicBase =>
        Uri.TryCreate(PublicBaseUrl?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
}

/// <summary>
/// Switches for the second factor. They gate ENROLMENT only: an account that already has a second factor is challenged at every local sign-in
/// whether or not the switch is still on, so turning one off can never silently downgrade an enrolled account.
/// </summary>
internal sealed class MfaOptions
{
    /// <summary>Let signed-in local accounts enrol an authenticator app (TOTP, RFC 6238).</summary>
    public bool Totp { get; set; }

    /// <summary>
    /// Let local accounts register WebAuthn passkeys and sign in with them. Needs <c>Signup:PublicBaseUrl</c> (the passkey's relying party is that origin).
    /// A passkey is created with user verification required, so a passkey sign-in counts as password + second factor.
    /// </summary>
    public bool Passkeys { get; set; }

    /// <summary>Name shown in the authenticator app next to the account email.</summary>
    public string Issuer { get; set; } = "FlowLedger";
}
