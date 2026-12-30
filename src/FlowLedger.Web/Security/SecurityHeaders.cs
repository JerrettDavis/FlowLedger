using System.Security.Cryptography;

namespace FlowLedger.Web.Security;

/// <summary>
/// Browser security headers for the Blazor Web App (Interactive Server, MudBlazor).
/// <list type="bullet">
/// <item>No framing (clickjacking): <c>frame-ancestors 'none'</c> + <c>X-Frame-Options: DENY</c>.</item>
/// <item><c>nosniff</c>, a strict referrer policy, and a restrictive Permissions-Policy.</item>
/// <item>CSP (outside Development: hot reload / the WASM debugger inject scripts): scripts only from self, plus
///   a per-request nonce for the inline
///   <c>&lt;ImportMap&gt;</c>. MudBlazor sets inline styles, so <c>style-src</c> needs <c>'unsafe-inline'</c>;
///   the Inter font is self-hosted from wwwroot/fonts. <c>form-action</c> is deliberately NOT set: the OIDC sign-out POST
///   redirects to the identity provider, which Chrome would block.</item>
/// </list>
/// </summary>
public static class SecurityHeaders
{
    private const string NonceItem = "fl-csp-nonce";

    /// <summary>The CSP nonce for this request (rendered on the inline import map in App.razor).</summary>
    public static string? Nonce(HttpContext? http) => http?.Items[NonceItem] as string;

    private const string TurnstileItem = "fl-csp-turnstile";
    private const string TurnstileOrigin = "https://challenges.cloudflare.com";

    /// <summary>The account page being served embeds the Cloudflare Turnstile widget: its CSP also allows that one origin (script, frame, connect).</summary>
    internal static void AllowTurnstile(HttpContext http) => http.Items[TurnstileItem] = true;

    // The Quiltt Connector (the in-app "Connect bank" flow) loads its script from the CDN, talks to Quiltt's API/auth hosts and
    // renders inside a Quiltt-hosted frame. Without these origins the browser blocks it and "Connect bank" fails with a generic error.
    private const string QuilttScriptOrigin = "https://cdn.quiltt.io";
    private const string QuilttConnectOrigins = "https://api.quiltt.io https://auth.quiltt.io";
    // The hosted connector uses quiltt.app and connector-specific subdomains.
    private const string QuilttFrameOrigins = "https://*.quiltt.io https://quiltt.app https://*.quiltt.app";

    public static string BuildCsp(string nonce) => BuildCsp(nonce, turnstile: false);

    internal static string BuildCsp(string nonce, bool turnstile, bool quiltt = false)
    {
        var script = new List<string> { "'self'", $"'nonce-{nonce}'" };
        var connect = new List<string> { "'self'" };
        var frame = new List<string>();
        if (turnstile)
        {
            script.Add(TurnstileOrigin);
            connect.Add(TurnstileOrigin);
            frame.Add(TurnstileOrigin);
        }

        if (quiltt)
        {
            script.Add(QuilttScriptOrigin);
            connect.Add(QuilttConnectOrigins);
            frame.Add(QuilttFrameOrigins);
        }

        var directives = new List<string>
        {
            "default-src 'self'",
            "script-src " + string.Join(' ', script),
            "style-src 'self' 'unsafe-inline'",
            "font-src 'self' data:",
            "img-src 'self' data: blob:",
            "connect-src " + string.Join(' ', connect),
            "worker-src 'self' blob:",
            "object-src 'none'",
            "base-uri 'self'",
            "frame-ancestors 'none'",
        };
        if (frame.Count > 0)
        {
            directives.Add("frame-src " + string.Join(' ', frame));
        }

        return string.Join("; ", directives);
    }

    public static IApplicationBuilder UseFlowLedgerSecurityHeaders(this IApplicationBuilder app, bool enableCsp, bool allowQuiltt = false) =>
        app.Use(async (http, next) =>
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            http.Items[NonceItem] = nonce;
            http.Response.OnStarting(() =>
            {
                var h = http.Response.Headers;
                h["X-Content-Type-Options"] = "nosniff";
                h["X-Frame-Options"] = "DENY";
                h["Referrer-Policy"] = "strict-origin-when-cross-origin";
                h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                if (enableCsp)
                {
                    h.ContentSecurityPolicy = BuildCsp(nonce, http.Items.ContainsKey(TurnstileItem), allowQuiltt);
                }
                else
                {
                    h.ContentSecurityPolicy = "frame-ancestors 'none'; object-src 'none'; base-uri 'self'";
                }

                return Task.CompletedTask;
            });
            await next();
        });
}
