using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// Social sign-in live check (#338). Everything here is read-only and needs no user login: the provider's public discovery document (issuer and
/// endpoints), the redirect URI the wizard shows against the public base URL rules, the shape of the client id and secret, and for Apple a client-secret
/// JWT that is generated and parsed back (or an existing one that is parsed). What it cannot prove is that the redirect URI is registered with the provider
/// or that the secret is the right one: only the provider can, and the result says so. No credential is ever put in a message.
/// </summary>
internal sealed class SocialSetupVerifier(IOidcDiscoveryProbe discovery, ISetupHost host, TimeProvider clock) : ISetupVerifier
{
    private sealed record Provider(string Name, string? DiscoveryUrl, string? Issuer, bool IssuerIsPrefix = false);

    private static readonly Dictionary<string, Provider> Providers = new(StringComparer.Ordinal)
    {
        ["social-google"] = new("Google", "https://accounts.google.com/.well-known/openid-configuration", "https://accounts.google.com"),
        ["social-microsoft"] = new("Microsoft", "https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration", "https://login.microsoftonline.com/", IssuerIsPrefix: true),
        ["social-apple"] = new("Apple", "https://appleid.apple.com/.well-known/openid-configuration", "https://appleid.apple.com"),
        ["social-facebook"] = new("Facebook", null, null),
        ["social-x"] = new("X", null, null),
    };

    public string Id => SetupRegistry.SocialVerifier;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Providers.TryGetValue(context.Step.Id, out var provider))
        {
            return new SetupVerifyResult(false, "This step is not a known social sign-in provider.");
        }

        var checks = new List<SetupCheck>();
        var redirect = CheckRedirectUri(context, checks);
        CheckClientId(context.Step.Id, context.Get("client-id")!, checks);

        if (context.Step.Id == "social-apple")
        {
            CheckAppleSecret(context, checks);
        }
        else
        {
            CheckClientSecret(context.Get("client-secret"), checks);
        }

        await CheckDiscoveryAsync(provider, checks, ct);

        checks.Add(new SetupCheck("Only " + provider.Name + " can prove", SetupCheck.Note,
            $"That the redirect URI{(redirect is null ? string.Empty : " " + redirect)} is registered in the {provider.Name} console and that the secret belongs to this client id. Press the sign-in button once to prove both."));

        var failed = checks.Where(c => c.Outcome == SetupCheck.Fail).ToList();
        var message = failed.Count > 0
            ? "Fix before relying on this provider: " + string.Join(" ", failed.Select(c => c.Detail))
            : $"{checks.Count(c => c.Outcome == SetupCheck.Pass).ToString(CultureInfo.InvariantCulture)} checks passed from this server ({string.Join(", ", checks.Where(c => c.Outcome == SetupCheck.Pass).Select(c => c.Name.ToLowerInvariant()))}). "
              + $"Only {provider.Name} can confirm the redirect URI is registered: sign in once to prove it.";
        return new SetupVerifyResult(failed.Count == 0, message, Checks: checks);
    }

    private string? CheckRedirectUri(SetupVerifyContext context, List<SetupCheck> checks)
    {
        const string name = "Redirect URI";
        var baseUrl = context.PublicBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, "The public address is not set, so there is no redirect URI to register. Set it on the Public address step."));
            return null;
        }

        var redirect = SetupRegistry.RedirectUri(context.Step.Id, baseUrl);
        var baseProblem = SetupFieldValidator.PublicBaseUrlError(baseUrl, host.IsDevelopment);
        if (baseProblem is not null || !Uri.TryCreate(redirect, UriKind.Absolute, out var uri))
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, $"The public address is not usable for a redirect URI: {baseProblem ?? "it is not an absolute URL"}"));
            return null;
        }

        var loopback = uri.IsLoopback || IsIpAddress(uri.Host);
        if (!host.IsDevelopment && loopback)
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, $"{redirect} uses localhost or a bare IP address, which providers refuse for a live redirect URI. Use your public https domain."));
            return redirect;
        }

        if (context.Step.Id == "social-apple" && (uri.Scheme != Uri.UriSchemeHttps || loopback))
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, "Apple only accepts an https return URL on a domain name (no localhost, no IP address)."));
            return redirect;
        }

        checks.Add(new SetupCheck(name, SetupCheck.Pass, $"Register exactly {redirect} (scheme, host and path must match character for character)."));
        return redirect;
    }

    private static bool IsIpAddress(string host) => System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _);

    private static void CheckClientId(string stepId, string clientId, List<SetupCheck> checks)
    {
        const string name = "Client id format";
        var (ok, hint) = stepId switch
        {
            "social-google" => (clientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal), "A Google client id ends with .apps.googleusercontent.com."),
            "social-facebook" => (clientId.Length is >= 6 and <= 20 && clientId.All(char.IsAsciiDigit), "A Facebook app id is a number (about 15 digits), not the app name."),
            "social-microsoft" => (Guid.TryParse(clientId, out _), "A Microsoft client id is the Application (client) ID, a GUID."),
            "social-apple" => (IsAppleServicesId(clientId), "An Apple client id is the Services ID in reverse-domain form (for example com.example.flowledger.web), not the App ID or team id."),
            _ => (clientId.Length >= 8 && !clientId.Any(char.IsWhiteSpace), "The X client id (OAuth 2.0) is a single token with no spaces."),
        };
        checks.Add(ok ? new SetupCheck(name, SetupCheck.Pass, "The client id has the right shape.") : new SetupCheck(name, SetupCheck.Fail, hint));
    }

    private static void CheckClientSecret(string? secret, List<SetupCheck> checks)
    {
        const string name = "Client secret format";
        checks.Add(secret is { Length: >= 8 } && !secret.Any(char.IsWhiteSpace)
            ? new SetupCheck(name, SetupCheck.Pass, "A secret is set and has no stray spaces or line breaks.")
            : new SetupCheck(name, SetupCheck.Fail, "The client secret is missing, very short or contains whitespace. Copy it again from the provider console."));
    }

    private void CheckAppleSecret(SetupVerifyContext context, List<SetupCheck> checks)
    {
        const string name = "Apple client secret";
        var clientId = context.Get("client-id")!;
        var now = clock.GetUtcNow();
        var given = context.Get("client-secret");
        if (given is not null)
        {
            var problem = AppleClientSecret.Inspect(given, clientId, context.Get("team-id"), context.Get("key-id"), now);
            checks.Add(problem is null
                ? new SetupCheck(name, SetupCheck.Pass, "The supplied client secret is a well-formed ES256 token for this Services ID, addressed to Apple and not expired. Apple secrets last at most six months: renew before then.")
                : new SetupCheck(name, SetupCheck.Fail, problem));
            return;
        }

        if (context.Get("team-id") is not { } teamId || context.Get("key-id") is not { } keyId || context.Get("private-key") is not { } privateKey)
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, "Apple needs either a client secret (JWT), or the team id, key id and private key together."));
            return;
        }

        var generated = AppleClientSecret.Generate(teamId, keyId, clientId, privateKey, now, out var error);
        if (generated is null)
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, error!));
            return;
        }

        var verifyProblem = AppleClientSecret.Inspect(generated, clientId, context.Get("team-id"), context.Get("key-id"), now);
        checks.Add(verifyProblem is null
            ? new SetupCheck(name, SetupCheck.Pass, "A client secret was generated from the team id, key id and private key and read back correctly. Apple still has to accept the key: only a real sign-in proves that.")
            : new SetupCheck(name, SetupCheck.Fail, verifyProblem));
    }

    private async Task CheckDiscoveryAsync(Provider provider, List<SetupCheck> checks, CancellationToken ct)
    {
        const string name = "Provider metadata";
        if (provider.DiscoveryUrl is null)
        {
            checks.Add(new SetupCheck(name, SetupCheck.Note, $"{provider.Name} publishes no public discovery document, so only the values above were checked."));
            return;
        }

        try
        {
            var metadata = await discovery.FetchAsync(provider.DiscoveryUrl, ct);
            var issuerOk = provider.IssuerIsPrefix
                ? metadata.Issuer.StartsWith(provider.Issuer!, StringComparison.Ordinal)
                : string.Equals(metadata.Issuer, provider.Issuer, StringComparison.Ordinal);
            if (!issuerOk)
            {
                checks.Add(new SetupCheck(name, SetupCheck.Fail, $"{provider.Name}'s discovery document names an unexpected issuer; something between this server and {provider.Name} is rewriting the response."));
            }
            else if (string.IsNullOrWhiteSpace(metadata.AuthorizationEndpoint) || string.IsNullOrWhiteSpace(metadata.TokenEndpoint))
            {
                checks.Add(new SetupCheck(name, SetupCheck.Fail, $"{provider.Name}'s discovery document has no authorization or token endpoint."));
            }
            else
            {
                checks.Add(new SetupCheck(name, SetupCheck.Pass, $"{provider.Name}'s discovery document is reachable, names the expected issuer and lists its endpoints."));
            }
        }
        catch (SetupProbeException ex)
        {
            checks.Add(new SetupCheck(name, SetupCheck.Fail, ex.Message));
        }
    }

    /// <summary>Reverse-domain form: two or more dot-separated labels of letters, digits and hyphens.</summary>
    private static bool IsAppleServicesId(string value)
    {
        var labels = value.Split('.');
        return labels.Length >= 2 && labels.All(l => l.Length > 0 && l[0] != '-' && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}

/// <summary>
/// Apple's client secret is an ES256 JWT signed with a Sign in with Apple key (<c>iss</c> team id, <c>sub</c> Services ID, <c>aud</c> appleid.apple.com, at
/// most six months). This builds one the way the sign-in handler does, and reads one back. Pure computation: no network, and no error text repeats an input.
/// </summary>
internal static class AppleClientSecret
{
    public const string Audience = "https://appleid.apple.com";
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(180);

    /// <summary>A signed secret valid for one hour (a probe never needs longer), or null with an operator-facing reason.</summary>
    public static string? Generate(string teamId, string keyId, string clientId, string privateKeyPem, DateTimeOffset now, out string? error)
    {
        error = null;
        if (!IsTenAlphanumeric(teamId))
        {
            error = "The team id should be 10 letters and digits (find it top right in the Apple developer portal).";
            return null;
        }

        if (!IsTenAlphanumeric(keyId))
        {
            error = "The key id should be 10 letters and digits (shown next to the Sign in with Apple key).";
            return null;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(privateKeyPem.Replace("\\n", "\n", StringComparison.Ordinal));
            if (key.KeySize != 256)
            {
                error = "The private key is not a P-256 key. Use the .p8 file Apple gave you for Sign in with Apple.";
                return null;
            }

            var header = Encode(new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = keyId });
            var payload = Encode(new Dictionary<string, object>
            {
                ["iss"] = teamId,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
                ["aud"] = Audience,
                ["sub"] = clientId,
            });
            var signingInput = header + "." + payload;
            var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
            return signingInput + "." + Base64Url(signature);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            // The framework's message can quote parts of the input; say only what the operator can act on.
            error = "The private key could not be read. Paste the whole .p8 file, including the BEGIN and END PRIVATE KEY lines.";
            return null;
        }
    }

    /// <summary>Null when the token is a well-formed Apple client secret for <paramref name="clientId"/>, otherwise what is wrong. Does not verify the signature (Apple's key is not available here).</summary>
    public static string? Inspect(string jwt, string clientId, string? teamId, string? keyId, DateTimeOffset now)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0))
        {
            return "The client secret is not a JWT (three dot-separated parts). Paste the generated token, or leave it empty and give the team id, key id and private key.";
        }

        try
        {
            using var header = JsonDocument.Parse(Decode(parts[0]));
            using var payload = JsonDocument.Parse(Decode(parts[1]));
            var h = header.RootElement;
            var p = payload.RootElement;
            if (Str(h, "alg") != "ES256")
            {
                return "The client secret must be signed with ES256, which is what Apple requires.";
            }

            if (string.IsNullOrWhiteSpace(Str(h, "kid")) || (keyId is not null && Str(h, "kid") != keyId))
            {
                return "The client secret's key id does not match the key id set here.";
            }

            if (string.IsNullOrWhiteSpace(Str(p, "iss")) || (teamId is not null && Str(p, "iss") != teamId))
            {
                return "The client secret was issued for a different team id than the one set here.";
            }

            if (Str(p, "sub") != clientId)
            {
                return "The client secret was made for a different Services ID than the client id set here.";
            }

            if (Str(p, "aud") != Audience)
            {
                return "The client secret is not addressed to Apple (aud should be " + Audience + ").";
            }

            if (!p.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out var expUnix))
            {
                return "The client secret has no expiry.";
            }

            var expires = DateTimeOffset.FromUnixTimeSeconds(expUnix);
            if (expires <= now)
            {
                return "The client secret has expired. Generate a new one (Apple secrets last at most six months).";
            }

            if (expires - now > MaxLifetime + TimeSpan.FromDays(1))
            {
                return "The client secret is valid for longer than Apple's six-month limit, so Apple will refuse it.";
            }

            return null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            return "The client secret could not be read as a JWT. Paste the generated token again.";
        }
    }

    private static bool IsTenAlphanumeric(string value) => value.Length == 10 && value.All(char.IsAsciiLetterOrDigit);

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Encode(object value) => Base64Url(JsonSerializer.SerializeToUtf8Bytes(value));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string part)
    {
        var s = part.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }
}

/// <summary>
/// Quiltt: value shape plus whether the Quiltt API answers from this server. Quiltt has no read-only credential check (the only call that takes the
/// server key mints a session, which creates a profile), so the key is deliberately not sent and the result says the first connection proves it.
/// </summary>
internal sealed class QuilttSetupVerifier(IQuilttProbe probe) : ISetupVerifier
{
    public string Id => SetupRegistry.Quiltt;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var checks = new List<SetupCheck>();
        var environment = context.Get("environment");
        checks.Add(environment is "sandbox" or "production"
            ? new SetupCheck("Environment", SetupCheck.Pass, $"Set to {environment}.")
            : new SetupCheck("Environment", SetupCheck.Fail, "Choose sandbox or production."));

        var key = context.Get("api-key");
        checks.Add(key is { Length: >= 16 } && !key.Any(char.IsWhiteSpace)
            ? new SetupCheck("API key format", SetupCheck.Pass, "A key is set and has no stray spaces or line breaks.")
            : new SetupCheck("API key format", SetupCheck.Fail, "The API key secret is missing, very short or contains whitespace. Copy it again from the Quiltt dashboard."));

        var connector = context.Get("connector");
        checks.Add(connector is not null && !connector.Any(char.IsWhiteSpace)
            ? new SetupCheck("Connector id format", SetupCheck.Pass, "A connector id is set.")
            : new SetupCheck("Connector id format", SetupCheck.Fail, "The connector id is missing or contains whitespace."));

        if (context.Get("webhook-secret") is null)
        {
            checks.Add(new SetupCheck("Webhook secret", SetupCheck.Note, "Not set: set it so incoming Quiltt webhooks can be verified."));
        }

        try
        {
            await probe.ProbeAsync(ct);
            checks.Add(new SetupCheck("Quiltt reachable", SetupCheck.Pass, "The Quiltt API answered from this server (no credential was sent)."));
        }
        catch (SetupProbeException ex)
        {
            checks.Add(new SetupCheck("Quiltt reachable", SetupCheck.Fail, ex.Message));
        }

        checks.Add(new SetupCheck("Only Quiltt can prove", SetupCheck.Note,
            "That the API key and connector id are valid: Quiltt has no read-only check for them (a session call would create a profile). Connect an account on the Connectors page to prove them."));

        var failed = checks.Where(c => c.Outcome == SetupCheck.Fail).ToList();
        return new SetupVerifyResult(failed.Count == 0,
            failed.Count > 0
                ? "Fix before connecting: " + string.Join(" ", failed.Select(c => c.Detail))
                : "The values look right and Quiltt is reachable. The key itself can only be proved by connecting an account on the Connectors page (Quiltt has no read-only credential check).",
            Checks: checks);
    }
}
