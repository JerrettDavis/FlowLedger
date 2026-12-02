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
}
