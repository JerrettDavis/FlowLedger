using Microsoft.Extensions.Configuration;

namespace FlowLedger.ServiceDefaults;

/// <summary>
/// Whether the Web app offers FlowLedger's own sign-up and login page (ADR 0022). This is separate from <see cref="SignUpMode"/>
/// (<c>Auth:SignUp:Mode</c>), which only governs who may create a tenant through the generic OIDC provider and defaults to InviteOnly.
/// </summary>
public enum PublicSignupMode
{
    /// <summary>Default. No local accounts, no social login, no FlowLedger login page: the default challenge goes straight to the OIDC provider.</summary>
    Closed,

    /// <summary>Local accounts and social logins exist, but a new tenant is only created for an email on <c>Signup:AllowedEmails</c> / <c>Signup:AllowedEmailDomains</c>.</summary>
    Invite,

    /// <summary>Anyone may register or sign in with an enabled social provider and gets their own tenant.</summary>
    Open,
}

/// <summary>Shared (Api, Web) reading of <c>Signup:Mode</c>.</summary>
public static class PublicSignup
{
    public const string ModeKey = "Signup:Mode";

    /// <summary>The effective mode; unset or blank is <see cref="PublicSignupMode.Closed"/>. An unknown value fails startup rather than silently opening or closing sign-up.</summary>
    public static PublicSignupMode Resolve(IConfiguration cfg)
    {
        var raw = cfg[ModeKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PublicSignupMode.Closed;
        }

        if (Enum.TryParse<PublicSignupMode>(raw.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode))
        {
            return mode;
        }

        throw new InvalidOperationException($"{ModeKey}='{raw}' is not valid. Use Closed, Invite or Open.");
    }

    public static bool Enabled(IConfiguration cfg) => Resolve(cfg) != PublicSignupMode.Closed;

    public static SignupInvites Invites(IConfiguration cfg) =>
        new(Values(cfg, "Signup:AllowedEmails"), Values(cfg, "Signup:AllowedEmailDomains"));

    private static List<string> Values(IConfiguration cfg, string key)
    {
        var section = cfg.GetSection(key);
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            values.Add(section.Value);
        }

        values.AddRange(section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v))!);
        return values;
    }
}

/// <summary>The invite list of <see cref="PublicSignupMode.Invite"/>: exact emails and email domains. Shared so the Web app and the API enforce the same list.</summary>
public sealed record SignupInvites(IReadOnlyList<string> Emails, IReadOnlyList<string> Domains)
{
    /// <summary>True when the email is an invited address or in an invited domain. Blank entries (unset compose passthrough) are ignored.</summary>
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
        return Emails.Any(e => !string.IsNullOrWhiteSpace(e) && string.Equals(e.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            || Domains.Any(d => !string.IsNullOrWhiteSpace(d) && string.Equals(d.Trim().TrimStart('@'), domain, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a login may create a tenant under <paramref name="mode"/>: Open always, Invite only for a VERIFIED invited email, Closed never.</summary>
    public bool AllowsNewTenant(PublicSignupMode mode, string? email, bool emailVerified) => mode switch
    {
        PublicSignupMode.Open => true,
        PublicSignupMode.Invite => emailVerified && IsInvited(email),
        _ => false,
    };
}
