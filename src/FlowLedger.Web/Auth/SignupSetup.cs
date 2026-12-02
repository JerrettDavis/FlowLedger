using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using FlowLedger.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Auth;

/// <summary>The social providers the configuration enabled, resolved once at startup.</summary>
internal sealed record EnabledExternalProviders(IReadOnlyList<ExternalProviderInfo> Providers);

/// <summary>Service registration for FlowLedger's own sign-up (ADR 0022). Only reached when <c>Signup:Mode</c> is not Closed.</summary>
internal static class SignupSetup
{
    public const string RateLimitPolicy = "fl-account";

    /// <summary>Requests per client IP per minute across register, login, forgot and reset (lockout already throttles password guessing per account).</summary>
    public const int RequestsPerMinute = 20;

    public static void Add(WebApplicationBuilder builder, OidcOptions oidc, AuthenticationBuilder auth)
    {
        _ = oidc;
        builder.Services.AddFlowLedgerIdentity(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(new EnabledExternalProviders(ExternalProviders.Enabled(builder.Configuration)));
        auth.AddFlowLedgerExternalProviders(builder.Configuration, OnExternalTicketAsync);

        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
    }

    public static ExternalProviderInfo? FindProvider(IServiceProvider services, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : services.GetService<EnabledExternalProviders>()?.Providers.FirstOrDefault(p => string.Equals(p.Scheme, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A social provider finished its token exchange: reduce the login to <c>(issuer, subject, email, email_verified)</c>, resolve the ledger tenant through the
    /// same <c>/api/users/resolve</c> mapping as every other source, and stamp the session claims so the cookie behaves like an OIDC session.
    /// </summary>
    internal static async Task OnExternalTicketAsync(TicketReceivedContext ctx, ExternalProviderInfo provider)
    {
        var services = ctx.HttpContext.RequestServices;
        var login = ctx.Principal is null ? null : ExternalProviders.Normalize(provider, ctx.Principal);
        if (login is null)
        {
            Reject(ctx);
            return;
        }

        var signup = services.GetRequiredService<IOptions<SignupOptions>>().Value;
        var user = await services.GetRequiredService<IUserResolver>().ResolveAsync(
            new ResolveRequest(login.Issuer, login.Subject, login.Email, login.EmailVerified, login.DisplayName,
                signup.AllowsNewTenant(login.Email, login.EmailVerified)),
            ctx.HttpContext.RequestAborted);
        if (user is null)
        {
            Reject(ctx);
            return;
        }

        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var identity = (ClaimsIdentity)ctx.Principal!.Identity!;
        AddIfMissing(identity, "sub", login.Subject);
        AddIfMissing(identity, "email", login.Email);
        AddIfMissing(identity, "name", login.DisplayName);
        SessionClaims.Add(identity, user, provider.Scheme, now);
        ctx.Properties!.Items[TenantMappingValidator.CheckedItem] = now.ToString("O", CultureInfo.InvariantCulture);
    }

    private static void AddIfMissing(ClaimsIdentity identity, string type, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && identity.FindFirst(type) is null)
        {
            identity.AddClaim(new Claim(type, value));
        }
    }

    private static void Reject(TicketReceivedContext ctx)
    {
        ctx.Response.Redirect("/auth/failed");
        ctx.HandleResponse();
    }
}
