using System.Globalization;
using System.Security.Claims;
using System.Text;
using FlowLedger.Identity;
using FlowLedger.Web.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Auth;

/// <summary>
/// FlowLedger's own login, register, confirm and password-reset endpoints (ADR 0022). Mapped only when <c>Signup:Mode</c> is not Closed. Every
/// endpoint is anonymous (the fallback policy otherwise requires sign-in), rate limited per client IP, and every POST is antiforgery protected.
/// </summary>
internal static class SignupEndpoints
{
    private const string Html = "text/html";

    public static void MapFlowLedgerSignupEndpoints(this WebApplication app, OidcOptions oidc)
    {
        var g = app.MapGroup("/auth").AllowAnonymous().RequireRateLimiting(SignupSetup.RateLimitPolicy);

        g.MapGet("/login", (HttpContext ctx, IAntiforgery af, EnabledExternalProviders providers, LegalLinks legal, IOptions<SignupOptions> signup, string? returnUrl, string? notice) =>
        {
            var target = AuthSetup.SafeLocal(returnUrl);
            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                return Results.Redirect(target);
            }

            return Page(ctx, AccountPages.SignInPage(Model(ctx, af), target, null, null, NoticeText(notice), providers.Providers,
                oidc.ShowsOidcOn(ctx.Request.Host.Host), registrationOpen: true, legal, passkeys: signup.Value.Mfa.Passkeys, captchaSiteKey: SignInCaptchaKey(signup.Value)), captcha: SignInCaptchaKey(signup.Value) is not null);
        });

        g.MapPost("/local/login", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IUserResolver resolver,
            IOptions<SignupOptions> signup, EnabledExternalProviders providers, LegalLinks legal) =>
        {
            var email = form["email"].ToString();
            var target = AuthSetup.SafeLocal(form["returnUrl"].ToString());
            var result = await accounts.LoginAsync(email, form["password"].ToString());

            string? error = result.Outcome switch
            {
                LoginOutcome.Succeeded => null,
                LoginOutcome.LockedOut => "Too many failed attempts. Try again in 15 minutes, or reset your password.",
                LoginOutcome.EmailNotConfirmed => "Confirm your email address first: use the link we sent you.",
                _ => "The email or password is incorrect.",
            };

            if (result.Outcome == LoginOutcome.MfaRequired && result.MfaTicket is { } ticket)
            {
                return Page(ctx, AccountPages.MfaChallenge(Model(ctx, af), ticket, target, null));
            }

            if (result.Identity is { } local)
            {
                if (await FinishLocalLoginAsync(ctx, local, resolver, signup.Value, target) is { } done)
                {
                    return done;
                }

                error = "This FlowLedger is invitation-only and that account is not on the invite list.";
            }

            return Page(ctx, AccountPages.SignInPage(Model(ctx, af), target, email, [error!], null, providers.Providers,
                oidc.ShowsOidcOn(ctx.Request.Host.Host), registrationOpen: true, legal, passkeys: signup.Value.Mfa.Passkeys, captchaSiteKey: SignInCaptchaKey(signup.Value)), StatusCodes.Status400BadRequest, captcha: SignInCaptchaKey(signup.Value) is not null);
        })
        // A filter (not a branch in the handler): a bot that fails the CAPTCHA is turned away before the password is looked at, so it can neither guess nor lock an account.
        .AddEndpointFilter(async (inv, next) =>
        {
            var ctx = inv.HttpContext;
            var signup = ctx.RequestServices.GetRequiredService<IOptions<SignupOptions>>().Value;
            if (!await SignInCaptchaPassedAsync(ctx, signup, ctx.RequestServices.GetRequiredService<ICaptchaVerifier>()))
            {
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                return Page(ctx, AccountPages.SignInPage(Model(ctx, ctx.RequestServices.GetRequiredService<IAntiforgery>()), AuthSetup.SafeLocal(form["returnUrl"].ToString()),
                    form["email"].ToString(), [CaptchaFailed], null, ctx.RequestServices.GetRequiredService<EnabledExternalProviders>().Providers,
                    oidc.ShowsOidcOn(ctx.Request.Host.Host), registrationOpen: true, ctx.RequestServices.GetRequiredService<LegalLinks>(),
                    passkeys: signup.Mfa.Passkeys, captchaSiteKey: SignInCaptchaKey(signup)), StatusCodes.Status400BadRequest, captcha: SignInCaptchaKey(signup) is not null);
            }

            return await next(inv);
        });

        // Step two of a sign-in with a second factor. Always mapped (not behind the Signup:Mfa switches): an enrolled account must be able to finish signing in.
        g.MapPost("/local/mfa", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IUserResolver resolver,
            IOptions<SignupOptions> signup, EnabledExternalProviders providers, LegalLinks legal) =>
        {
            var target = AuthSetup.SafeLocal(form["returnUrl"].ToString());
            var result = await accounts.CompleteMfaAsync(form["ticket"].ToString(), form["code"].ToString());
            if (result.Identity is { } local)
            {
                if (await FinishLocalLoginAsync(ctx, local, resolver, signup.Value, target) is { } done)
                {
                    return done;
                }

                return Page(ctx, AccountPages.SignInPage(Model(ctx, af), target, null, ["This FlowLedger is invitation-only and that account is not on the invite list."], null,
                    providers.Providers, oidc.ShowsOidcOn(ctx.Request.Host.Host), registrationOpen: true, legal, passkeys: signup.Value.Mfa.Passkeys, captchaSiteKey: SignInCaptchaKey(signup.Value)), StatusCodes.Status400BadRequest, captcha: SignInCaptchaKey(signup.Value) is not null);
            }

            if (result.MfaTicket is { } retry && result.Outcome == LoginOutcome.InvalidCredentials)
            {
                return Page(ctx, AccountPages.MfaChallenge(Model(ctx, af), retry, target, ["That code is not correct. Try again."]), StatusCodes.Status400BadRequest);
            }

            var message = result.Outcome == LoginOutcome.LockedOut
                ? "Too many failed attempts. Try again in 15 minutes, or reset your password."
                : "That sign-in expired. Enter your email and password again.";
            return Page(ctx, AccountPages.SignInPage(Model(ctx, af), target, null, [message], null, providers.Providers,
                oidc.ShowsOidcOn(ctx.Request.Host.Host), registrationOpen: true, legal, passkeys: signup.Value.Mfa.Passkeys, captchaSiteKey: SignInCaptchaKey(signup.Value)), StatusCodes.Status400BadRequest, captcha: SignInCaptchaKey(signup.Value) is not null);
        });

        g.MapGet("/register", (HttpContext ctx, IAntiforgery af, IOptions<SignupOptions> signup, LegalLinks legal, string? returnUrl) =>
            Page(ctx, AccountPages.Register(Model(ctx, af), AuthSetup.SafeLocal(returnUrl), null, null, null, SiteKey(signup.Value), legal), captcha: SiteKey(signup.Value) is not null));

        g.MapPost("/register", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IOptions<SignupOptions> signup,
            ICaptchaVerifier captcha, LegalLinks legal) =>
        {
            var target = AuthSetup.SafeLocal(form["returnUrl"].ToString());
            var siteKey = SiteKey(signup.Value);
            if (siteKey is not null && !await captcha.VerifyAsync(form[AccountPages.CaptchaField].ToString(), ClientIp(ctx), ctx.RequestAborted))
            {
                return Page(ctx, AccountPages.Register(Model(ctx, af), target, form["email"].ToString(), form["displayName"].ToString(), [CaptchaFailed], siteKey, legal),
                    StatusCodes.Status400BadRequest, captcha: true);
            }

            var result = await accounts.RegisterAsync(form["email"].ToString(), form["displayName"].ToString(), PublicBase(ctx, signup.Value), ctx.RequestAborted, ClientIp(ctx));
            if (result.Outcome != RegisterOutcome.Accepted)
            {
                return Page(ctx, AccountPages.Register(Model(ctx, af), target, form["email"].ToString(), form["displayName"].ToString(), result.Errors, siteKey, legal),
                    StatusCodes.Status400BadRequest, captcha: siteKey is not null);
            }

            // Identical for a new address, an existing one, and (in Invite mode) one that is not invited: no account enumeration.
            return Page(ctx, AccountPages.Message("Check your email",
                "If that address can be registered, we have sent a link. Open it to confirm the address and choose your password.", true,
                "Back to sign in", $"/auth/login?returnUrl={Uri.EscapeDataString(target)}"));
        });

        // The emailed link only SHOWS the choose-a-password step (it is not used up by a mail scanner's GET); the POST redeems it and signs in.
        g.MapGet("/confirm-email", async (HttpContext ctx, IAntiforgery af, LocalAccountService accounts, Guid? uid, string? token) =>
            uid is not null && !string.IsNullOrWhiteSpace(token) && await accounts.IsConfirmationLinkValidAsync(uid.Value, token)
                ? Page(ctx, AccountPages.ChoosePassword(Model(ctx, af), uid.Value, token, null))
                : LinkNotValid(ctx));

        g.MapPost("/confirm-email", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IUserResolver resolver,
            IOptions<SignupOptions> signup) =>
        {
            if (!Guid.TryParse(form["uid"].ToString(), out var uid))
            {
                return LinkNotValid(ctx);
            }

            var token = form["token"].ToString();
            var result = await accounts.CompleteRegistrationAsync(uid, token, form["password"].ToString(), ctx.RequestAborted);
            if (result.Outcome == ResetOutcome.InvalidToken)
            {
                return LinkNotValid(ctx);
            }

            if (result.Identity is not { } local)
            {
                return Page(ctx, AccountPages.ChoosePassword(Model(ctx, af), uid, token, result.Errors), StatusCodes.Status400BadRequest);
            }

            var user = await resolver.ResolveAsync(
                new ResolveRequest(LocalIdentityConstants.Issuer, local.Subject.ToString("D"), local.Email, local.EmailVerified, local.DisplayName,
                    signup.Value.AllowsNewTenant(local.Email, local.EmailVerified)),
                ctx.RequestAborted);
            if (user is null)
            {
                return Page(ctx, AccountPages.Message("Account created", "Your account is ready, but this FlowLedger is invitation-only and that address is not on the invite list.", false, "Back to sign in", "/auth/login"),
                    StatusCodes.Status403Forbidden);
            }

            await SignInAsync(ctx, local, user, "/");
            return Results.Redirect("/");
        });
        g.MapGet("/forgot-password", (HttpContext ctx, IAntiforgery af, IOptions<SignupOptions> signup) =>
            Page(ctx, AccountPages.ForgotPassword(Model(ctx, af), null, null, SiteKey(signup.Value)), captcha: SiteKey(signup.Value) is not null));

        g.MapPost("/forgot-password", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IOptions<SignupOptions> signup,
            ICaptchaVerifier captcha) =>
        {
            var siteKey = SiteKey(signup.Value);
            if (siteKey is not null && !await captcha.VerifyAsync(form[AccountPages.CaptchaField].ToString(), ClientIp(ctx), ctx.RequestAborted))
            {
                return Page(ctx, AccountPages.ForgotPassword(Model(ctx, af), null, [CaptchaFailed], siteKey), StatusCodes.Status400BadRequest, captcha: true);
            }

            await accounts.RequestPasswordResetAsync(form["email"].ToString(), PublicBase(ctx, signup.Value), ctx.RequestAborted, ClientIp(ctx));
            return Page(ctx, AccountPages.Message("Check your email",
                "If that address has an account, we have sent a link to reset the password.", true, "Back to sign in", "/auth/login"));
        });

        g.MapGet("/reset-password", (HttpContext ctx, IAntiforgery af, Guid? uid, string? token) =>
            uid is null || string.IsNullOrWhiteSpace(token)
                ? Page(ctx, AccountPages.Message("Link not valid", "This reset link is invalid or has expired.", false, "Request a new one", "/auth/forgot-password"), StatusCodes.Status400BadRequest)
                : Page(ctx, AccountPages.ResetPassword(Model(ctx, af), uid.Value, token, null)));

        g.MapPost("/reset-password", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts) =>
        {
            if (!Guid.TryParse(form["uid"].ToString(), out var uid))
            {
                return Page(ctx, AccountPages.Message("Link not valid", "This reset link is invalid or has expired.", false, "Request a new one", "/auth/forgot-password"), StatusCodes.Status400BadRequest);
            }

            var token = form["token"].ToString();
            var result = await accounts.ResetPasswordAsync(uid, token, form["password"].ToString());
            return result.Outcome switch
            {
                ResetOutcome.Succeeded => Page(ctx, AccountPages.Message("Password changed", "Your password has been changed. You can sign in now.", true, "Sign in", "/auth/login")),
                ResetOutcome.InvalidToken => Page(ctx, AccountPages.Message("Link not valid", "This reset link is invalid or has expired.", false, "Request a new one", "/auth/forgot-password"), StatusCodes.Status400BadRequest),
                _ => Page(ctx, AccountPages.ResetPassword(Model(ctx, af), uid, token, result.Errors), StatusCodes.Status400BadRequest),
            };
        });

        // Signed-in local accounts only (the fallback policy requires sign-in; a session from OIDC or a social provider has no local password to change).
        var account = app.MapGroup("/auth").RequireAuthorization().RequireRateLimiting(SignupSetup.RateLimitPolicy);

        account.MapGet("/change-password", (HttpContext ctx, IAntiforgery af) =>
            IsLocalSession(ctx.User) ? Page(ctx, AccountPages.ChangePassword(Model(ctx, af), null)) : Results.NotFound());

        account.MapPost("/change-password", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts) =>
        {
            if (!IsLocalSession(ctx.User) || !Guid.TryParse(ctx.User.FindFirstValue("sub"), out var userId))
            {
                return Results.NotFound();
            }

            var result = await accounts.ChangePasswordAsync(userId, form["currentPassword"].ToString(), form["password"].ToString());
            if (result.Outcome != ResetOutcome.Succeeded)
            {
                return Page(ctx, AccountPages.ChangePassword(Model(ctx, af), result.Errors), StatusCodes.Status400BadRequest);
            }

            // The security stamp rotated, so this session is already stale: end it and sign in again with the new password.
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/auth/login?notice=passwordchanged");
        });

        // Second factor management. The page and "turn off" are always there (an enrolled account must be able to leave); enrolment only with Signup:Mfa:Totp.
        account.MapGet("/security", async (HttpContext ctx, IAntiforgery af, LocalAccountService accounts, LocalPasskeyService passkeys, IOptions<SignupOptions> signup, string? notice) =>
            await LocalUserAsync(ctx, accounts) is { } status
                ? Page(ctx, AccountPages.Security(Model(ctx, af), status, signup.Value.Mfa.Totp, null,
                    notice switch { "totpoff" => "The authenticator app is off.", "passkeyadded" => "Passkey added.", "passkeyremoved" => "Passkey removed.", _ => null },
                    signup.Value.Mfa.Passkeys ? await passkeys.ListAsync(LocalUserId(ctx.User)!.Value) : null, signup.Value.Mfa.Passkeys))
                : Results.NotFound());

        account.MapPost("/security/totp/disable", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, IOptions<SignupOptions> signup) =>
        {
            if (LocalUserId(ctx.User) is not { } userId || await accounts.GetMfaStatusAsync(userId) is not { } status)
            {
                return Results.NotFound();
            }

            var result = await accounts.DisableTotpAsync(userId, form["password"].ToString(), form["code"].ToString());
            if (result.Outcome != MfaChangeOutcome.Succeeded)
            {
                return Page(ctx, AccountPages.Security(Model(ctx, af), status, signup.Value.Mfa.Totp, [MfaMessage(result.Outcome)], null), StatusCodes.Status400BadRequest);
            }

            await RefreshStampAsync(ctx, result.SecurityStamp!);
            return Results.Redirect("/auth/security?notice=totpoff");
        });

        if (app.Services.GetRequiredService<IOptions<SignupOptions>>().Value.Mfa.Totp)
        {
            account.MapGet("/security/totp", async (HttpContext ctx, IAntiforgery af, LocalAccountService accounts) =>
            {
                if (LocalUserId(ctx.User) is not { } userId)
                {
                    return Results.NotFound();
                }

                if (await accounts.BeginTotpSetupAsync(userId) is not { } setup)
                {
                    return Results.Redirect("/auth/security");
                }

                await RefreshStampAsync(ctx, setup.SecurityStamp); // creating the key rotated the stamp
                return Page(ctx, AccountPages.TotpEnrol(Model(ctx, af), setup, null));
            });

            account.MapPost("/security/totp/enable", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts) =>
            {
                if (LocalUserId(ctx.User) is not { } userId)
                {
                    return Results.NotFound();
                }

                var result = await accounts.EnableTotpAsync(userId, form["password"].ToString(), form["code"].ToString());
                if (result.Outcome == MfaChangeOutcome.NotAvailable)
                {
                    return Results.Redirect("/auth/security");
                }

                if (result.Outcome != MfaChangeOutcome.Succeeded)
                {
                    return await accounts.BeginTotpSetupAsync(userId) is { } setup
                        ? Page(ctx, AccountPages.TotpEnrol(Model(ctx, af), setup, [MfaMessage(result.Outcome)]), StatusCodes.Status400BadRequest)
                        : Results.Redirect("/auth/security");
                }

                await RefreshStampAsync(ctx, result.SecurityStamp!);
                return Page(ctx, AccountPages.RecoveryCodes(result.RecoveryCodes));
            });
        }

        PasskeyEndpoints.Map(g, account, app);

        // Social login: a plain GET challenge (the provider's state/correlation cookies protect the callback). Only providers the configuration enabled exist.
        g.MapGet("/external/{provider}", (HttpContext ctx, string provider, string? returnUrl) =>
            SignupSetup.FindProvider(ctx.RequestServices, provider) is { } p
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = AuthSetup.SafeLocal(returnUrl) }, [p.Scheme])
                : Results.NotFound());

        // The OIDC provider (Authentik): offered, and reachable, only on ShowOnHosts. A hidden button alone would not stop a hand-typed URL.
        g.MapGet("/oidc", (HttpContext ctx, string? returnUrl) =>
            oidc.ShowsOidcOn(ctx.Request.Host.Host)
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = AuthSetup.SafeLocal(returnUrl) }, [OpenIdConnectDefaults.AuthenticationScheme])
                : Results.NotFound());
    }

    /// <summary>Resolves the ledger tenant and signs the session in. Null when the instance is invitation-only and the address is not invited.</summary>
    internal static async Task<IResult?> FinishLocalLoginAsync(HttpContext ctx, LocalIdentity local, IUserResolver resolver, SignupOptions signup, string target, bool redirect = true)
    {
        var user = await resolver.ResolveAsync(
            new ResolveRequest(LocalIdentityConstants.Issuer, local.Subject.ToString("D"), local.Email, local.EmailVerified, local.DisplayName,
                signup.AllowsNewTenant(local.Email, local.EmailVerified)),
            ctx.RequestAborted);
        if (user is null)
        {
            return null;
        }

        await SignInAsync(ctx, local, user, target, redirect);
        return Results.Redirect(target);
    }

    /// <summary>
    /// Changing the second factor rotates the security stamp, which would end THIS session too. Re-issue the cookie with the new stamp (same claims, same
    /// start time) so only the account's other sessions are signed out.
    /// </summary>
    private static async Task RefreshStampAsync(HttpContext ctx, string newStamp)
    {
        var current = await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (current.Principal?.Identity is not ClaimsIdentity old)
        {
            return;
        }

        var identity = new ClaimsIdentity(old.Claims.Where(c => c.Type != SessionClaims.StampClaim), old.AuthenticationType, old.NameClaimType, old.RoleClaimType);
        identity.AddClaim(new Claim(SessionClaims.StampClaim, newStamp));
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), current.Properties);
    }

    /// <param name="redirect">False for script-driven sign-ins (passkeys): the cookie handler would otherwise answer the fetch with a 302 instead of letting the script navigate.</param>
    private static async Task SignInAsync(HttpContext ctx, LocalIdentity local, ResolvedLogin user, string target, bool redirect = true)
    {
        var now = (ctx.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var identity = new ClaimsIdentity("local", "name", "role");
        identity.AddClaim(new Claim("sub", local.Subject.ToString("D")));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, local.Subject.ToString("D")));
        identity.AddClaim(new Claim("email", local.Email));
        identity.AddClaim(new Claim("email_verified", "true"));
        identity.AddClaim(new Claim("name", string.IsNullOrWhiteSpace(local.DisplayName) ? local.Email : local.DisplayName));
        SessionClaims.Add(identity, user, SessionClaims.Local, now);
        identity.AddClaim(new Claim(SessionClaims.StampClaim, local.SecurityStamp));

        var props = new AuthenticationProperties { RedirectUri = redirect ? target : null };
        // Just resolved: the first periodic mapping re-check is due one interval from now.
        props.Items[TenantMappingValidator.CheckedItem] = now.ToString("O", CultureInfo.InvariantCulture);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), props);
    }

    internal static AccountPages.PageModel Model(HttpContext ctx, IAntiforgery af)
    {
        var tokens = af.GetAndStoreTokens(ctx);
        return new AccountPages.PageModel(tokens.FormFieldName, tokens.RequestToken ?? string.Empty);
    }

    private const string CaptchaFailed = "Please complete the verification and try again.";

    /// <summary>The Turnstile site key when a CAPTCHA is configured, else null (no widget, no verification).</summary>
    private static string? SiteKey(SignupOptions signup) => signup.Captcha.Enabled ? signup.Captcha.SiteKey : null;

    /// <summary>The site key when the CAPTCHA is also required on sign-in (<c>Signup:Captcha:OnLogin</c>), else null.</summary>
    private static string? SignInCaptchaKey(SignupOptions signup) => signup.Captcha.EnabledOnSignIn ? signup.Captcha.SiteKey : null;

    /// <summary>True when no CAPTCHA is required on sign-in, or the posted token verifies (the verifier fails closed).</summary>
    private static async Task<bool> SignInCaptchaPassedAsync(HttpContext ctx, SignupOptions signup, ICaptchaVerifier captcha) =>
        SignInCaptchaKey(signup) is null
        || await captcha.VerifyAsync((await ctx.Request.ReadFormAsync(ctx.RequestAborted))[AccountPages.CaptchaField].ToString(), ClientIp(ctx), ctx.RequestAborted);

    private static string? ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();

    internal static Guid? LocalUserId(ClaimsPrincipal user) =>
        IsLocalSession(user) && Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    private static async Task<MfaStatus?> LocalUserAsync(HttpContext ctx, LocalAccountService accounts) =>
        LocalUserId(ctx.User) is { } id ? await accounts.GetMfaStatusAsync(id) : null;

    internal static string MfaMessage(MfaChangeOutcome outcome) => outcome switch
    {
        MfaChangeOutcome.InvalidPassword => "The password is incorrect.",
        MfaChangeOutcome.InvalidCode => "That code is not correct.",
        MfaChangeOutcome.LockedOut => "Too many failed attempts. Try again in 15 minutes.",
        _ => "That is not available.",
    };

    private static bool IsLocalSession(ClaimsPrincipal user) =>
        string.Equals(user.FindFirstValue(SessionClaims.LoginSourceClaim), SessionClaims.Local, StringComparison.Ordinal);

    internal static IResult Page(HttpContext ctx, string html, int status = StatusCodes.Status200OK, bool captcha = false)
    {
        if (captcha)
        {
            SecurityHeaders.AllowTurnstile(ctx);
        }

        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Content(html, Html, Encoding.UTF8, status);
    }

    private static IResult LinkNotValid(HttpContext ctx) =>
        Page(ctx, AccountPages.Message("Link not valid", "This confirmation link is invalid, already used, or has expired. Register again to get a new one.", false, "Back to sign in", "/auth/login"),
            StatusCodes.Status400BadRequest);

    private static string? NoticeText(string? notice) => notice switch
    {
        "signedout" => "You have been signed out.",
        "passwordchanged" => "Your password has been changed. Sign in with the new one.",
        _ => null,
    };

    /// <summary>
    /// The origin for emailed links. Configured <c>Signup:PublicBaseUrl</c> always wins; the request origin is only a Development fallback
    /// (startup refuses to run without the setting elsewhere), because the Host header is attacker-controlled when AllowedHosts is "*".
    /// </summary>
    internal static Uri PublicBase(HttpContext ctx, SignupOptions signup) =>
        signup.PublicBase ?? new Uri($"{ctx.Request.Scheme}://{ctx.Request.Host}");
}
