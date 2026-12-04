using System.Text;
using FlowLedger.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Auth;

/// <summary>
/// WebAuthn passkey routes (#313), mapped only with <c>Signup:Mfa:Passkeys</c>. The ceremony state travels in a short-lived, encrypted, HttpOnly cookie;
/// JSON posts carry the antiforgery token in the <c>RequestVerificationToken</c> header (the script sends it).
/// </summary>
internal static class PasskeyEndpoints
{
    private const string CeremonyCookie = "fl.pk";
    private const int MaxCredentialBytes = 32 * 1024;

    public static void Map(RouteGroupBuilder g, RouteGroupBuilder account, WebApplication app)
    {
        if (!app.Services.GetRequiredService<IOptions<SignupOptions>>().Value.Mfa.Passkeys)
        {
            return;
        }

        // Passkeys (WebAuthn). Everything below exists only with Signup:Mfa:Passkeys. The ceremony state travels in a short-lived, encrypted, HttpOnly cookie.
        g.MapGet("/passkey.js", () => Results.Text(PasskeyScript.Source, "text/javascript", Encoding.UTF8));

        g.MapPost("/passkey/login/options", async (HttpContext ctx, LocalPasskeyService passkeys) =>
        {
            var challenge = await passkeys.BeginLoginAsync(ctx);
            SetCeremonyCookie(ctx, challenge.ProtectedState);
            return Results.Content(challenge.OptionsJson, "application/json", Encoding.UTF8);
        });

        g.MapPost("/passkey/login", async (HttpContext ctx, IAntiforgery af, LocalPasskeyService passkeys, IUserResolver resolver, IOptions<SignupOptions> signup, string? returnUrl) =>
        {
            if (!await ValidAntiforgeryAsync(ctx, af))
            {
                return Results.BadRequest();
            }

            var target = AuthSetup.SafeLocal(returnUrl);
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            var local = await passkeys.CompleteLoginAsync(ctx, body.Length > MaxCredentialBytes ? null : body, ctx.Request.Cookies[CeremonyCookie]);
            ctx.Response.Cookies.Delete(CeremonyCookie, new CookieOptions { Path = "/auth" });
            if (local is null || await SignupEndpoints.FinishLocalLoginAsync(ctx, local, resolver, signup.Value, target, redirect: false) is null)
            {
                return Results.Unauthorized();
            }

            return Results.Json(new { redirect = target });
        });

        account.MapPost("/security/passkeys/options", async (HttpContext ctx, IFormCollection form, LocalPasskeyService passkeys) =>
        {
            if (SignupEndpoints.LocalUserId(ctx.User) is not { } userId)
            {
                return Results.NotFound();
            }

            var (outcome, challenge) = await passkeys.BeginRegistrationAsync(ctx, userId, form["password"].ToString());
            if (challenge is null)
            {
                return Results.BadRequest(new { error = outcome.ToString() });
            }

            SetCeremonyCookie(ctx, challenge.ProtectedState);
            return Results.Content(challenge.OptionsJson, "application/json", Encoding.UTF8);
        });

        account.MapPost("/security/passkeys", async (HttpContext ctx, IAntiforgery af, LocalPasskeyService passkeys) =>
        {
            if (SignupEndpoints.LocalUserId(ctx.User) is not { } userId)
            {
                return Results.NotFound();
            }

            if (!await ValidAntiforgeryAsync(ctx, af))
            {
                return Results.BadRequest();
            }

            string? name = null;
            string? credential = null;
            try
            {
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                if (doc.RootElement.TryGetProperty("credential", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    credential = c.GetRawText();
                }

                name = doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest();
            }

            var outcome = await passkeys.CompleteRegistrationAsync(ctx, userId, credential is { Length: <= MaxCredentialBytes } ? credential : null, name, ctx.Request.Cookies[CeremonyCookie]);
            ctx.Response.Cookies.Delete(CeremonyCookie, new CookieOptions { Path = "/auth" });
            return outcome == PasskeyOutcome.Succeeded ? Results.Ok() : Results.BadRequest();
        });

        account.MapPost("/security/passkeys/remove", async (HttpContext ctx, IFormCollection form, IAntiforgery af, LocalAccountService accounts, LocalPasskeyService passkeys,
            IOptions<SignupOptions> signup) =>
        {
            if (SignupEndpoints.LocalUserId(ctx.User) is not { } userId || await accounts.GetMfaStatusAsync(userId) is not { } status)
            {
                return Results.NotFound();
            }

            var outcome = await passkeys.RemoveAsync(userId, form["id"].ToString(), form["password"].ToString());
            if (outcome != PasskeyOutcome.Succeeded)
            {
                return SignupEndpoints.Page(ctx, AccountPages.Security(SignupEndpoints.Model(ctx, af), status, signup.Value.Mfa.Totp, [outcome == PasskeyOutcome.LockedOut ? SignupEndpoints.MfaMessage(MfaChangeOutcome.LockedOut) : "The password is incorrect or the passkey was not found."], null,
                    await passkeys.ListAsync(userId), true), StatusCodes.Status400BadRequest);
            }

            return Results.Redirect("/auth/security?notice=passkeyremoved");
        });
    }

    private static void SetCeremonyCookie(HttpContext ctx, string value) =>
        ctx.Response.Cookies.Append(CeremonyCookie, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/auth",
            MaxAge = LocalPasskeyService.CeremonyLifetime,
        });

    /// <summary>JSON posts cannot carry the antiforgery form field, so the script sends the token in the <c>RequestVerificationToken</c> header.</summary>
    private static async Task<bool> ValidAntiforgeryAsync(HttpContext ctx, IAntiforgery af)
    {
        try
        {
            await af.ValidateRequestAsync(ctx);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }
}
