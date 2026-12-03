using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Identity;

/// <summary>One social sign-in provider FlowLedger knows about.</summary>
/// <param name="Scheme">The authentication scheme name; also the URL slug (<c>/auth/external/{Scheme}</c>, case-insensitive).</param>
/// <param name="Issuer">The ledger issuer string. Permanent: it is half of the <c>(issuer, subject)</c> mapping key.</param>
/// <param name="DisplayName">Button label.</param>
/// <param name="ProviderVerifiesEmail">True only when the provider's own verified-email claim can be believed. Otherwise the email is treated as unverified and never auto-links.</param>
internal sealed record ExternalProviderInfo(string Scheme, string Issuer, string DisplayName, bool ProviderVerifiesEmail);

/// <summary>A social login reduced to the same shape as every other source: (issuer, subject, email, email_verified).</summary>
internal sealed record ExternalLogin(string Issuer, string Subject, string? Email, bool EmailVerified, string? DisplayName);

/// <summary>
/// Social providers, each enabled only when <c>Auth:External:&lt;Name&gt;:ClientId</c> and <c>ClientSecret</c> are set (Apple may instead give
/// <c>TeamId</c>, <c>KeyId</c> and <c>PrivateKey</c> and have the client secret generated). Nothing here registers an OAuth app.
/// </summary>
internal static class ExternalProviders
{
    public const string ConfigSection = "Auth:External";

    public static readonly ExternalProviderInfo Google = new("Google", "google", "Google", ProviderVerifiesEmail: true);
    public static readonly ExternalProviderInfo Facebook = new("Facebook", "facebook", "Facebook", ProviderVerifiesEmail: false);
    public static readonly ExternalProviderInfo Microsoft = new("Microsoft", "microsoft", "Microsoft", ProviderVerifiesEmail: false);
    public static readonly ExternalProviderInfo Apple = new("Apple", "apple", "Apple", ProviderVerifiesEmail: true);
    public static readonly ExternalProviderInfo X = new("X", "x", "X", ProviderVerifiesEmail: false);

    public static IReadOnlyList<ExternalProviderInfo> All { get; } = [Google, Facebook, Microsoft, Apple, X];

    /// <summary>The providers the configuration enables, in display order.</summary>
    public static IReadOnlyList<ExternalProviderInfo> Enabled(IConfiguration cfg) =>
        All.Where(p => IsEnabled(cfg, p)).ToList();

    public static bool IsEnabled(IConfiguration cfg, ExternalProviderInfo provider)
    {
        var section = cfg.GetSection($"{ConfigSection}:{provider.Scheme}");
        if (string.IsNullOrWhiteSpace(section["ClientId"]))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(section["ClientSecret"]))
        {
            return true;
        }

        return provider == Apple
            && !string.IsNullOrWhiteSpace(section["TeamId"]) && !string.IsNullOrWhiteSpace(section["KeyId"]) && !string.IsNullOrWhiteSpace(section["PrivateKey"]);
    }

    /// <summary>
    /// Normalises a signed-in social principal. The subject is the provider's stable user id (never the email); the email is only marked verified
    /// when the provider is one that verifies it AND its claim says so.
    /// </summary>
    public static ExternalLogin? Normalize(ExternalProviderInfo provider, ClaimsPrincipal principal)
    {
        var subject = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var email = principal.FindFirstValue(ClaimTypes.Email) ?? principal.FindFirstValue("email");
        var claimedVerified = string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase);
        var verified = provider.ProviderVerifiesEmail && claimedVerified && !string.IsNullOrWhiteSpace(email);
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.FindFirstValue("name");
        return new ExternalLogin(provider.Issuer, subject.Trim(), string.IsNullOrWhiteSpace(email) ? null : email.Trim(), verified, name);
    }

    /// <summary>
    /// Registers the enabled providers on <paramref name="auth"/>. Each one signs in to the shared cookie scheme directly;
    /// <paramref name="onTicket"/> runs at <c>OnTicketReceived</c> (after the provider's token exchange) to resolve the ledger tenant.
    /// </summary>
    public static AuthenticationBuilder AddFlowLedgerExternalProviders(
        this AuthenticationBuilder auth, IConfiguration cfg, Func<TicketReceivedContext, ExternalProviderInfo, Task> onTicket)
    {
        foreach (var provider in Enabled(cfg))
        {
            var section = cfg.GetSection($"{ConfigSection}:{provider.Scheme}");
            var p = provider;
            Task Hook(TicketReceivedContext ctx) => onTicket(ctx, p);

            if (p == Google)
            {
                auth.AddGoogle(Google.Scheme, o =>
                {
                    Common(o, section);
                    o.ClaimActions.MapJsonKey("email_verified", "email_verified");
                    o.Events.OnTicketReceived = Hook;
                    o.Events.OnRemoteFailure = RemoteFailure;
                });
            }
            else if (p == Facebook)
            {
                auth.AddFacebook(Facebook.Scheme, o =>
                {
                    o.AppId = section["ClientId"]!;
                    o.AppSecret = section["ClientSecret"]!;
                    o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                    o.SaveTokens = false;
                    o.Fields.Add("email");
                    o.Events.OnTicketReceived = Hook;
                    o.Events.OnRemoteFailure = RemoteFailure;
                });
            }
            else if (p == Microsoft)
            {
                auth.AddMicrosoftAccount(Microsoft.Scheme, o =>
                {
                    Common(o, section);
                    o.Events.OnTicketReceived = Hook;
                    o.Events.OnRemoteFailure = RemoteFailure;
                });
            }
            else if (p == Apple)
            {
                auth.AddApple(Apple.Scheme, o =>
                {
                    Common(o, section);
                    o.TeamId = section["TeamId"] ?? string.Empty;
                    o.KeyId = section["KeyId"] ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(section["ClientSecret"]))
                    {
                        var pem = section["PrivateKey"]!;
                        o.GenerateClientSecret = true;
                        o.PrivateKey = (_, _) => Task.FromResult(pem.AsMemory());
                    }

                    o.Events.OnTicketReceived = Hook;
                    o.Events.OnRemoteFailure = RemoteFailure;
                });
            }
            else if (p == X)
            {
                auth.AddTwitter(X.Scheme, o =>
                {
                    Common(o, section);
                    o.Events.OnTicketReceived = Hook;
                    o.Events.OnRemoteFailure = RemoteFailure;
                });
            }
        }

        return auth;
    }

    /// <summary>The user denied consent or the provider errored: end at the same neutral failure page as OIDC instead of an unhandled exception.</summary>
    private static Task RemoteFailure(RemoteFailureContext ctx)
    {
        ctx.Response.Redirect("/auth/failed");
        ctx.HandleResponse();
        return Task.CompletedTask;
    }

    private static void Common(Microsoft.AspNetCore.Authentication.OAuth.OAuthOptions o, IConfigurationSection section)
    {
        o.ClientId = section["ClientId"]!;
        o.ClientSecret = section["ClientSecret"] ?? string.Empty;
        o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.SaveTokens = false;
    }
}
