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

    public bool Enabled => Mode != PublicSignupMode.Closed;

    /// <summary>True when a login with this email may be given a brand-new tenant.</summary>
    public bool AllowsNewTenant(string? email, bool emailVerified) => Mode switch
    {
        PublicSignupMode.Open => true,
        PublicSignupMode.Invite => emailVerified && IsInvited(email),
        _ => false,
    };

    /// <summary>True when the email is on the invite list (exact address or domain). Blank list entries (unset compose passthrough) are ignored.</summary>
    public bool IsInvited(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return false;
        }

        var domain = trimmed[(at + 1)..];
        return AllowedEmails.Any(e => !string.IsNullOrWhiteSpace(e) && string.Equals(e.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            || AllowedEmailDomains.Any(d => !string.IsNullOrWhiteSpace(d) && string.Equals(d.Trim().TrimStart('@'), domain, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The public origin for emailed links, or null when not configured (or not an absolute http(s) URL).</summary>
    public Uri? PublicBase =>
        Uri.TryCreate(PublicBaseUrl?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
}
