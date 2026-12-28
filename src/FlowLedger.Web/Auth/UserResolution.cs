using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Auth;

/// <summary>
/// A login normalised to the one shape every source reduces to (ADR 0022): OIDC provider, local account or social provider all become
/// <c>(issuer, subject, email, email_verified)</c> and go through the same <c>POST /api/users/resolve</c> mapping.
/// </summary>
internal sealed record ResolveRequest(string Issuer, string Subject, string? Email, bool EmailVerified, string? DisplayName, bool AllowProvisioning);

internal sealed record ResolvedLogin(Guid UserId, Guid TenantId, bool IsHousehold);

/// <summary>Maps a normalised login to its ledger user and tenant. Behind an interface so sign-in tests need no API.</summary>
internal interface IUserResolver
{
    /// <summary>The resolved user, or null when sign-up is closed for this login (the API answered 403). Other failures throw.</summary>
    Task<ResolvedLogin?> ResolveAsync(ResolveRequest request, CancellationToken ct);
}

/// <summary>The API-backed resolver: the trusted Web backend calls <c>/api/users/resolve</c> with the API key (there is no tenant yet).</summary>
internal sealed class ApiUserResolver(IHttpClientFactory clients, IOptions<FlowLedger.Web.ApiClient.ApiAuthOptions> apiAuth) : IUserResolver
{
    public async Task<ResolvedLogin?> ResolveAsync(ResolveRequest request, CancellationToken ct)
    {
        var http = clients.CreateClient(AuthSetup.IdentityClientName);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/users/resolve")
        {
            Content = JsonContent.Create(new
            {
                issuer = request.Issuer,
                subject = request.Subject,
                email = request.Email,
                emailVerified = request.EmailVerified,
                displayName = request.DisplayName,
                // #145: an unknown login only gets a new tenant when the sign-up policy allows it.
                allowProvisioning = request.AllowProvisioning,
            }),
        };
        req.Headers.TryAddWithoutValidation("X-Api-Key", apiAuth.Value.Key);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        var user = await resp.Content.ReadFromJsonAsync<ResolveResponse>(cancellationToken: ct)
                   ?? throw new InvalidOperationException("Empty user-resolution response.");
        return new ResolvedLogin(user.UserId, user.TenantId, user.IsHousehold);
    }

    private sealed record ResolveResponse(Guid UserId, Guid TenantId, bool IsHousehold = false);
}

/// <summary>The claims every signed-in session carries, whatever the login source, so tenant routing and revalidation work identically.</summary>
internal static class SessionClaims
{
    /// <summary>Which source signed the session in: <see cref="Oidc"/>, <see cref="Local"/>, or a social provider scheme (Google, Apple, ...). Absent on sessions issued before ADR 0022 (treated as OIDC).</summary>
    public const string LoginSourceClaim = "fl_login_source";

    /// <summary>The account's security stamp at sign-in (local sessions only). A different current stamp (password reset or change) ends the session.</summary>
    public const string StampClaim = "fl_stamp";

    public const string Oidc = "oidc";
    public const string Local = "local";

    /// <summary>How recent a sign-in must be to count as a confirmation for destructive account actions by a login that has no local password (#316).</summary>
    public static readonly TimeSpan FreshSignInWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// True when the session began (the <see cref="AuthSetup.SessionStartClaim"/>, stamped at sign-in and never renewed) within <see cref="FreshSignInWindow"/>.
    /// A missing or unparsable claim is NOT fresh: this fails closed.
    /// </summary>
    public static bool IsFreshSignIn(ClaimsPrincipal? principal, DateTimeOffset now) =>
        long.TryParse(principal?.FindFirst(AuthSetup.SessionStartClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
        && now - DateTimeOffset.FromUnixTimeSeconds(seconds) is var age && age >= TimeSpan.Zero - TimeSpan.FromMinutes(1) && age <= FreshSignInWindow;

    public static void Add(ClaimsIdentity identity, ResolvedLogin user, string source, DateTimeOffset now)
    {
        identity.AddClaim(new Claim(AuthSetup.TenantClaim, user.TenantId.ToString()));
        identity.AddClaim(new Claim(AuthSetup.UserClaim, user.UserId.ToString()));
        // #159: when this session began; the absolute lifetime cap counts from here and survives sliding renewals.
        identity.AddClaim(new Claim(AuthSetup.SessionStartClaim, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(LoginSourceClaim, source));
        if (user.IsHousehold)
        {
            identity.AddClaim(new Claim(HouseholdAccess.Claim, "true"));
        }
    }

    /// <summary>
    /// False only for a local-account session whose security stamp no longer matches its account (password reset or change, or deletion), or when the
    /// identity store is not available at all (sign-up was switched off). Sessions from other sources are not judged here.
    /// </summary>
    public static async Task<bool> IsLocalSessionCurrentAsync(ClaimsPrincipal? principal, IServiceProvider services)
    {
        if (principal?.Identity?.IsAuthenticated != true
            || !string.Equals(principal.FindFirst(LoginSourceClaim)?.Value, Local, StringComparison.Ordinal))
        {
            return true;
        }

        var accounts = services.GetService<FlowLedger.Identity.LocalAccountService>();
        return accounts is not null
            && Guid.TryParse(principal.FindFirst("sub")?.Value, out var id)
            && await accounts.IsSessionCurrentAsync(id, principal.FindFirst(StampClaim)?.Value);
    }

    /// <summary>True for a session that must end at the OIDC provider on logout (OIDC sessions and pre-ADR-0022 sessions with no source claim).</summary>
    public static bool IsOidcSession(ClaimsPrincipal? user, OidcOptions oidc)
    {
        if (!oidc.Enabled)
        {
            return false;
        }

        var source = user?.FindFirst(LoginSourceClaim)?.Value;
        return string.IsNullOrEmpty(source) || string.Equals(source, Oidc, StringComparison.Ordinal);
    }
}
