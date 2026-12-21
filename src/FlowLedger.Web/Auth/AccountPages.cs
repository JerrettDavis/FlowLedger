using System.Net;
using System.Text;
using FlowLedger.Identity;

namespace FlowLedger.Web.Auth;

/// <summary>
/// The sign-in, register and password pages as plain server-rendered HTML. They are deliberately outside the Blazor app: the app's router renders
/// interactive, and a page that sets the auth cookie must be a normal request. Every dynamic value is HTML-encoded; there is no inline script.
/// </summary>
internal static class AccountPages
{
    internal sealed record PageModel(string AntiforgeryField, string AntiforgeryToken);

    private const string Css =
        "body{margin:0;min-height:100vh;display:grid;place-items:center;background:#f4f6f8;color:#1b1f23;font:16px/1.5 system-ui,-apple-system,Segoe UI,Roboto,sans-serif}" +
        "main{width:min(24rem,92vw);background:#fff;border:1px solid #d8dee4;border-radius:12px;padding:1.75rem;box-shadow:0 1px 3px rgba(0,0,0,.08)}" +
        "h1{font-size:1.4rem;margin:0 0 1rem}label{display:block;font-weight:600;margin:.75rem 0 .25rem}" +
        "input[type=email],input[type=password],input[type=text]{width:100%;box-sizing:border-box;padding:.6rem .7rem;border:1px solid #8c959f;border-radius:8px;font:inherit}" +
        "button,.btn{display:block;width:100%;box-sizing:border-box;margin-top:1rem;padding:.65rem;border:0;border-radius:8px;background:#0b5fff;color:#fff;font:inherit;font-weight:600;text-align:center;text-decoration:none;cursor:pointer}" +
        ".btn.alt{background:#fff;color:#1b1f23;border:1px solid #8c959f}.msg{margin:.5rem 0;padding:.6rem .8rem;border-radius:8px}" +
        ".err{background:#ffebe9;color:#82071e}.ok{background:#dafbe1;color:#116329}.sep{margin:1.25rem 0 0;text-align:center;color:#57606a;font-size:.9rem}" +
        "p.links{margin:1rem 0 0;font-size:.9rem;display:flex;justify-content:space-between}a{color:#0b5fff}" +
        "main.wide{width:min(46rem,94vw)}.tpl{border:2px dashed #9a6700;background:#fff8c5;color:#4d2d00}.legal{margin:1rem 0 0;font-size:.85rem;text-align:center}" +
        "h2{font-size:1.1rem;margin:1.5rem 0 .25rem}.ph{background:#fff8c5;color:#4d2d00;padding:0 .25rem;border-radius:4px}" +
        "@media (prefers-color-scheme:dark){body{background:#0d1117;color:#e6edf3}main{background:#161b22;border-color:#30363d}input{background:#0d1117;color:#e6edf3;border-color:#6e7681}" +
        ".btn.alt{background:#161b22;color:#e6edf3;border-color:#6e7681}.tpl,.ph{background:#3b2f0a;color:#f2cc60;border-color:#bb8009}.err{background:#4c1d1d;color:#ffb3ad}.ok{background:#14351f;color:#9be9a8}a{color:#79b8ff}}";

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Page(string title, string body) => Document(title, body, wide: false);

    /// <summary>The shared page shell (one <c>main</c>, one <c>h1</c>, <c>lang</c> set). <paramref name="wide"/> widens it for reading text such as the legal pages.</summary>
    internal static string Document(string title, string body, bool wide) =>
        "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
        $"<meta name=\"robots\" content=\"noindex\"><title>{E(title)} - FlowLedger</title><style>{Css}</style></head><body><main{(wide ? " class=\"wide\"" : string.Empty)}><h1>{E(title)}</h1>{body}</main></body></html>";

    /// <summary>The Privacy / Terms links shown under the sign-in and sign-up forms; empty when the instance shows none (#316).</summary>
    internal static string LegalFooter(LegalLinks? legal) =>
        legal is not { Enabled: true }
            ? string.Empty
            : $"<p class=\"legal\"><a href=\"{E(legal.TermsHref)}\" rel=\"noopener\">Terms of Service</a> &middot; <a href=\"{E(legal.PrivacyHref)}\" rel=\"noopener\">Privacy Policy</a></p>";

    private static string Messages(IEnumerable<string>? errors, string? notice)
    {
        var sb = new StringBuilder();
        foreach (var error in errors ?? [])
        {
            sb.Append("<div class=\"msg err\" role=\"alert\">").Append(E(error)).Append("</div>");
        }

        if (!string.IsNullOrEmpty(notice))
        {
            sb.Append("<div class=\"msg ok\" role=\"status\">").Append(E(notice)).Append("</div>");
        }

        return sb.ToString();
    }

    private static string Hidden(PageModel m) =>
        $"<input type=\"hidden\" name=\"{E(m.AntiforgeryField)}\" value=\"{E(m.AntiforgeryToken)}\">";

    private static string ReturnField(string returnUrl) =>
        $"<input type=\"hidden\" name=\"returnUrl\" value=\"{E(returnUrl)}\">";

    public static string SignInPage(PageModel m, string returnUrl, string? email, IEnumerable<string>? errors, string? notice,
        IReadOnlyList<ExternalProviderInfo> providers, bool showOidc, bool registrationOpen, LegalLinks? legal = null, bool passkeys = false, string? captchaSiteKey = null)
    {
        var q = Uri.EscapeDataString(returnUrl);
        var sb = new StringBuilder(Messages(errors, notice));
        sb.Append("<form method=\"post\" action=\"/auth/local/login\">").Append(Hidden(m)).Append(ReturnField(returnUrl));
        sb.Append("<label for=\"email\">Email</label><input id=\"email\" name=\"email\" type=\"email\" autocomplete=\"username\" required maxlength=\"254\" value=\"").Append(E(email)).Append("\">");
        sb.Append("<label for=\"password\">Password</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required maxlength=\"256\">");
        sb.Append(Captcha(captchaSiteKey));
        sb.Append("<button type=\"submit\">Sign in</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/auth/forgot-password\">Forgot password?</a>");
        if (registrationOpen)
        {
            sb.Append("<a href=\"/auth/register?returnUrl=").Append(q).Append("\">Create an account</a>");
        }

        sb.Append("</p>");
        if (providers.Count > 0 || showOidc)
        {
            sb.Append("<p class=\"sep\">or continue with</p>");
            foreach (var p in providers)
            {
                sb.Append("<a class=\"btn alt\" href=\"/auth/external/").Append(E(p.Scheme)).Append("?returnUrl=").Append(q).Append("\">").Append(E(p.DisplayName)).Append("</a>");
            }

            if (showOidc)
            {
                sb.Append("<a class=\"btn alt\" href=\"/auth/oidc?returnUrl=").Append(q).Append("\">Organisation sign-in</a>");
            }
        }

        if (passkeys)
        {
            sb.Append("<p class=\"sep\">or</p><button type=\"button\" class=\"btn alt\" data-passkey-login data-field=\"").Append(E(m.AntiforgeryField))
                .Append("\" data-token=\"").Append(E(m.AntiforgeryToken)).Append("\" data-return=\"").Append(E(returnUrl)).Append("\">Sign in with a passkey</button>")
                .Append("<div class=\"msg err\" role=\"alert\" id=\"passkey-msg\" hidden></div><script src=\"").Append(PasskeyScript.Path).Append("\" defer></script>");
        }

        sb.Append(LegalFooter(legal));
        return Page("Sign in", sb.ToString());
    }

    /// <summary>The Cloudflare Turnstile widget (it fills the <c>cf-turnstile-response</c> field of the form it sits in). Empty when no CAPTCHA is configured.</summary>
    private static string Captcha(string? siteKey) =>
        string.IsNullOrEmpty(siteKey)
            ? string.Empty
            : $"<div class=\"cf-turnstile\" data-sitekey=\"{E(siteKey)}\"></div><script src=\"{TurnstileScript}\" async defer></script>";

    internal const string TurnstileScript = "https://challenges.cloudflare.com/turnstile/v0/api.js";
    internal const string CaptchaField = "cf-turnstile-response";

    public static string Register(PageModel m, string returnUrl, string? email, string? displayName, IEnumerable<string>? errors, string? captchaSiteKey = null, LegalLinks? legal = null)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<form method=\"post\" action=\"/auth/register\">").Append(Hidden(m)).Append(ReturnField(returnUrl));
        sb.Append("<label for=\"displayName\">Name (optional)</label><input id=\"displayName\" name=\"displayName\" type=\"text\" autocomplete=\"name\" maxlength=\"")
            .Append(LocalAccountService.MaxDisplayNameLength).Append("\" value=\"").Append(E(displayName)).Append("\">");
        sb.Append("<label for=\"email\">Email</label><input id=\"email\" name=\"email\" type=\"email\" autocomplete=\"email\" required maxlength=\"254\" value=\"").Append(E(email)).Append("\">");
        sb.Append("<p>We will email you a link to confirm the address. You choose your password after opening it.</p>");
        sb.Append(Captcha(captchaSiteKey));
        if (legal is { Enabled: true })
        {
            sb.Append("<p>Please read the <a href=\"").Append(E(legal.TermsHref)).Append("\" rel=\"noopener\">Terms of Service</a> and the <a href=\"")
                .Append(E(legal.PrivacyHref)).Append("\" rel=\"noopener\">Privacy Policy</a> before creating an account.</p>");
        }

        sb.Append("<button type=\"submit\">Send confirmation link</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/auth/login?returnUrl=").Append(Uri.EscapeDataString(returnUrl)).Append("\">Already have an account?</a></p>");
        sb.Append(LegalFooter(legal));
        return Page("Create your account", sb.ToString());
    }

    /// <summary>The page the confirmation link opens: proof of mailbox control has been given, now the password is chosen.</summary>
    public static string ChoosePassword(PageModel m, Guid userId, string token, IEnumerable<string>? errors)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<form method=\"post\" action=\"/auth/confirm-email\">").Append(Hidden(m));
        sb.Append("<input type=\"hidden\" name=\"uid\" value=\"").Append(userId.ToString("D")).Append("\"><input type=\"hidden\" name=\"token\" value=\"").Append(E(token)).Append("\">");
        sb.Append("<label for=\"password\">Choose a password (at least 10 characters)</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"new-password\" required minlength=\"10\" maxlength=\"256\">");
        sb.Append("<button type=\"submit\">Confirm email and create account</button></form>");
        return Page("Almost done", sb.ToString());
    }

    public static string ChangePassword(PageModel m, IEnumerable<string>? errors)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<form method=\"post\" action=\"/auth/change-password\">").Append(Hidden(m));
        sb.Append("<label for=\"currentPassword\">Current password</label><input id=\"currentPassword\" name=\"currentPassword\" type=\"password\" autocomplete=\"current-password\" required maxlength=\"256\">");
        sb.Append("<label for=\"password\">New password (at least 10 characters)</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"new-password\" required minlength=\"10\" maxlength=\"256\">");
        sb.Append("<button type=\"submit\">Change password</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/\">Cancel</a></p>");
        return Page("Change your password", sb.ToString());
    }

    public static string ForgotPassword(PageModel m, string? notice, IEnumerable<string>? errors = null, string? captchaSiteKey = null)
    {
        var sb = new StringBuilder(Messages(errors, notice));
        sb.Append("<form method=\"post\" action=\"/auth/forgot-password\">").Append(Hidden(m));
        sb.Append("<label for=\"email\">Email</label><input id=\"email\" name=\"email\" type=\"email\" autocomplete=\"email\" required maxlength=\"254\">");
        sb.Append(Captcha(captchaSiteKey));
        sb.Append("<button type=\"submit\">Send reset link</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/auth/login\">Back to sign in</a></p>");
        return Page("Reset your password", sb.ToString());
    }

    public static string ResetPassword(PageModel m, Guid userId, string token, IEnumerable<string>? errors)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<form method=\"post\" action=\"/auth/reset-password\">").Append(Hidden(m));
        sb.Append("<input type=\"hidden\" name=\"uid\" value=\"").Append(userId.ToString("D")).Append("\"><input type=\"hidden\" name=\"token\" value=\"").Append(E(token)).Append("\">");
        sb.Append("<label for=\"password\">New password (at least 10 characters)</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"new-password\" required minlength=\"10\" maxlength=\"256\">");
        sb.Append("<button type=\"submit\">Set new password</button></form>");
        return Page("Choose a new password", sb.ToString());
    }

    /// <summary>Step two of a sign-in: the password was right and the account has a second factor. The ticket is a short-lived, encrypted pointer, not a session.</summary>
    public static string MfaChallenge(PageModel m, string ticket, string returnUrl, IEnumerable<string>? errors)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<form method=\"post\" action=\"/auth/local/mfa\">").Append(Hidden(m)).Append(ReturnField(returnUrl));
        sb.Append("<input type=\"hidden\" name=\"ticket\" value=\"").Append(E(ticket)).Append("\">");
        sb.Append("<p>Enter the 6 digit code from your authenticator app, or one of your recovery codes.</p>");
        sb.Append("<label for=\"code\">Code</label><input id=\"code\" name=\"code\" type=\"text\" inputmode=\"numeric\" autocomplete=\"one-time-code\" required maxlength=\"64\" autofocus>");
        sb.Append("<button type=\"submit\">Verify</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/auth/login\">Start again</a></p>");
        return Page("Two-step verification", sb.ToString());
    }

    /// <summary>The account security page: second-factor status and the way into enrolment (when the operator turned it on) or removal.</summary>
    public static string Security(PageModel m, MfaStatus status, bool totpEnrolmentOpen, IEnumerable<string>? errors, string? notice,
        IReadOnlyList<PasskeyView>? passkeys = null, bool passkeysOpen = false)
    {
        var sb = new StringBuilder(Messages(errors, notice));
        if (status.TotpEnabled)
        {
            sb.Append("<p>Authenticator app: <strong>on</strong>. Recovery codes left: ").Append(status.RecoveryCodesLeft).Append(".</p>");
            sb.Append("<form method=\"post\" action=\"/auth/security/totp/disable\">").Append(Hidden(m));
            sb.Append("<label for=\"password\">Current password</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required maxlength=\"256\">");
            sb.Append("<label for=\"code\">Authenticator or recovery code</label><input id=\"code\" name=\"code\" type=\"text\" inputmode=\"numeric\" autocomplete=\"one-time-code\" required maxlength=\"64\">");
            sb.Append("<button type=\"submit\">Turn off authenticator app</button></form>");
        }
        else if (totpEnrolmentOpen)
        {
            sb.Append("<p>Authenticator app: <strong>off</strong>. Add a second step to your sign-in.</p><a class=\"btn\" href=\"/auth/security/totp\">Set up authenticator app</a>");
        }
        else
        {
            sb.Append("<p>Authenticator app: <strong>off</strong>. Second-step sign-in is not available on this server.</p>");
        }

        if (passkeysOpen)
        {
            sb.Append("<h2>Passkeys</h2>");
            if (passkeys is { Count: > 0 })
            {
                sb.Append("<ul>");
                foreach (var key in passkeys)
                {
                    sb.Append("<li>").Append(E(key.Name)).Append(" <form method=\"post\" action=\"/auth/security/passkeys/remove\" style=\"display:inline\">").Append(Hidden(m))
                        .Append("<input type=\"hidden\" name=\"id\" value=\"").Append(E(key.Id)).Append("\">")
                        .Append("<label for=\"rm-").Append(E(key.Id)).Append("\">Password to remove</label><input id=\"rm-").Append(E(key.Id))
                        .Append("\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required maxlength=\"256\"><button type=\"submit\">Remove</button></form></li>");
                }

                sb.Append("</ul>");
            }
            else
            {
                sb.Append("<p>No passkeys yet. A passkey replaces your password and second step with your device lock.</p>");
            }

            sb.Append("<label for=\"passkey-name\">Name (for example &quot;Laptop&quot;)</label><input id=\"passkey-name\" type=\"text\" maxlength=\"").Append(LocalPasskeyService.MaxNameLength).Append("\">");
            sb.Append("<label for=\"passkey-password\">Current password</label><input id=\"passkey-password\" type=\"password\" autocomplete=\"current-password\" maxlength=\"256\">");
            sb.Append("<button type=\"button\" data-passkey-add data-field=\"").Append(E(m.AntiforgeryField)).Append("\" data-token=\"").Append(E(m.AntiforgeryToken)).Append("\">Add a passkey</button>");
            sb.Append("<div class=\"msg err\" role=\"alert\" id=\"passkey-msg\" hidden></div><script src=\"").Append(PasskeyScript.Path).Append("\" defer></script>");
        }

        sb.Append("<p class=\"links\"><a href=\"/auth/change-password\">Change password</a><a href=\"/\">Back to FlowLedger</a></p>");
        return Page("Account security", sb.ToString());
    }

    /// <summary>The enrolment step: the secret (also as a link a phone can open) and a form that proves the app works.</summary>
    public static string TotpEnrol(PageModel m, TotpSetup setup, IEnumerable<string>? errors)
    {
        var sb = new StringBuilder(Messages(errors, null));
        sb.Append("<p>In your authenticator app choose &quot;enter a setup key&quot; (time-based) and type this key:</p>");
        sb.Append("<p><code>").Append(E(setup.SharedKey)).Append("</code></p>");
        sb.Append("<p>On a phone you can also <a href=\"").Append(E(setup.OtpAuthUri.AbsoluteUri)).Append("\">open it in the app directly</a>.</p>");
        sb.Append("<form method=\"post\" action=\"/auth/security/totp/enable\">").Append(Hidden(m));
        sb.Append("<label for=\"code\">6 digit code from the app</label><input id=\"code\" name=\"code\" type=\"text\" inputmode=\"numeric\" autocomplete=\"one-time-code\" required maxlength=\"16\">");
        sb.Append("<label for=\"password\">Current password</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required maxlength=\"256\">");
        sb.Append("<button type=\"submit\">Turn on</button></form>");
        sb.Append("<p class=\"links\"><a href=\"/auth/security\">Cancel</a></p>");
        return Page("Set up authenticator app", sb.ToString());
    }

    /// <summary>Shown exactly once, right after enabling.</summary>
    public static string RecoveryCodes(IReadOnlyList<string> codes)
    {
        var sb = new StringBuilder("<div class=\"msg ok\" role=\"status\">Authenticator app is on.</div>");
        sb.Append("<p>Keep these recovery codes somewhere safe. Each works once if you lose your phone. They are not shown again.</p><ul>");
        foreach (var code in codes)
        {
            sb.Append("<li><code>").Append(E(code)).Append("</code></li>");
        }

        sb.Append("</ul><a class=\"btn\" href=\"/auth/security\">Done</a>");
        return Page("Recovery codes", sb.ToString());
    }

    /// <summary>A terminal message with a link onward (confirmation result, "check your email", password changed).</summary>
    public static string Message(string title, string text, bool success, string linkText, string linkHref)
    {
        var cls = success ? "ok" : "err";
        var role = success ? "status" : "alert";
        return Page(title,
            $"<div class=\"msg {cls}\" role=\"{role}\">{E(text)}</div><a class=\"btn\" href=\"{E(linkHref)}\">{E(linkText)}</a>");
    }
}
