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

    public bool Enabled => Mode != PublicSignupMode.Closed;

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
