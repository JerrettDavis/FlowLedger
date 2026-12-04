using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlowLedger.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>
/// A software authenticator (WebAuthn "none" attestation, ES256): enough to run the real server-side verification end to end without a browser.
/// </summary>
internal sealed class VirtualAuthenticator(string rpId, string origin)
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _credentialId = RandomNumberGenerator.GetBytes(32);
    private uint _counter;

    public string CredentialId => WebEncoders.Base64UrlEncode(_credentialId);

    /// <summary>Answers a <c>navigator.credentials.create</c> request: returns the JSON the browser's <c>toJSON()</c> would.</summary>
    public string Create(string optionsJson, string? originOverride = null)
    {
        using var options = JsonDocument.Parse(optionsJson);
        var challenge = options.RootElement.GetProperty("challenge").GetString()!;
        var clientData = ClientData("webauthn.create", challenge, originOverride);

        var p = _key.ExportParameters(false);
        var cose = Cbor.Concat(
            [0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01],
            [0x21], Cbor.Bytes(p.Q.X!), [0x22], Cbor.Bytes(p.Q.Y!));
        var authData = Cbor.Concat(
            SHA256.HashData(Encoding.UTF8.GetBytes(rpId)),
            [0x45], // user present | user verified | attested credential data
            Counter(0),
            new byte[16],
            [(byte)(_credentialId.Length >> 8), (byte)_credentialId.Length], _credentialId, cose);
        var attestation = Cbor.Concat(
            [0xA3], Cbor.Text("fmt"), Cbor.Text("none"), Cbor.Text("attStmt"), [0xA0], Cbor.Text("authData"), Cbor.Bytes(authData));

        return JsonSerializer.Serialize(new
        {
            id = CredentialId,
            rawId = CredentialId,
            type = "public-key",
            response = new { clientDataJSON = B64(clientData), attestationObject = B64(attestation), transports = new[] { "internal" } },
            clientExtensionResults = new { },
        });
    }

    /// <summary>Answers a <c>navigator.credentials.get</c> request.</summary>
    public string Get(string optionsJson, string userHandleB64, bool userVerified = true, string? originOverride = null, bool corruptSignature = false)
    {
        using var options = JsonDocument.Parse(optionsJson);
        var challenge = options.RootElement.GetProperty("challenge").GetString()!;
        var clientData = ClientData("webauthn.get", challenge, originOverride);
        var authData = Cbor.Concat(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), [(byte)(userVerified ? 0x05 : 0x01)], Counter(++_counter));
        var signature = _key.SignData(Cbor.Concat(authData, SHA256.HashData(clientData)), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        if (corruptSignature)
        {
            signature[^1] ^= 0xFF;
        }

        return JsonSerializer.Serialize(new
        {
            id = CredentialId,
            rawId = CredentialId,
            type = "public-key",
            response = new { clientDataJSON = B64(clientData), authenticatorData = B64(authData), signature = B64(signature), userHandle = userHandleB64 },
            clientExtensionResults = new { },
        });
    }

    private byte[] ClientData(string type, string challenge, string? originOverride) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin = originOverride ?? origin, crossOrigin = false });

    private static byte[] Counter(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    private static string B64(byte[] bytes) => WebEncoders.Base64UrlEncode(bytes);
}

internal static class Cbor
{
    public static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    public static byte[] Bytes(byte[] value) => Concat(Header(0x40, value.Length), value);

    public static byte[] Text(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        return Concat(Header(0x60, utf8.Length), utf8);
    }

    private static byte[] Header(byte major, int length) => length switch
    {
        < 24 => [(byte)(major | length)],
        < 256 => [(byte)(major | 24), (byte)length],
        _ => [(byte)(major | 25), (byte)(length >> 8), (byte)length],
    };
}

/// <summary>#313: WebAuthn passkeys for local accounts, behind <c>Signup:Mfa:Passkeys</c>. Real handler verification against a software authenticator.</summary>
public sealed partial class PasskeyTests
{
    private const string Password = "correct horse battery staple";
    private const string Email = "pk@example.com";
    private const string Origin = "https://app.example.com";
    private const string RpId = "app.example.com";

    private static Dictionary<string, string?> OnConfig() =>
        SignupTestHost.Config("Open", oidc: false, ("Signup:Mfa:Passkeys", "true"), ("Signup:PublicBaseUrl", Origin));

    private sealed record Page(string Field, string Token);

    [Fact]
    public async Task Flag_off_has_no_passkey_routes_button_or_script()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open", oidc: false, ("Signup:PublicBaseUrl", Origin)));

        host.RoutePatterns.Should().NotContain(p => p.Contains("passkey", StringComparison.OrdinalIgnoreCase));
        var browser = host.Browser();
        (await browser.GetAsync("/auth/passkey.js")).Response.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await browser.GetAsync("/auth/login")).Body.Should().NotContain("passkey");
    }

    [Fact]
    public async Task The_login_page_offers_the_button_and_the_script_is_a_same_origin_file()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var browser = host.Browser();

        var (_, login) = await browser.GetAsync("/auth/login");
        login.Should().Contain("data-passkey-login").And.Contain("src=\"/auth/passkey.js\"").And.NotContain("<script>");
        var (script, body) = await browser.GetAsync("/auth/passkey.js");
        script.StatusCode.Should().Be(HttpStatusCode.OK);
        script.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        body.Should().Contain("parseCreationOptionsFromJSON").And.Contain("RequestVerificationToken");
    }

    [Fact]
    public async Task A_registered_passkey_signs_in_and_is_listed_then_removable_only_with_the_password()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var authenticator = new VirtualAuthenticator(RpId, Origin);
        var owner = host.Browser();
        await RegisterAndConfirmAsync(host, owner);
        var page = await SecurityPageAsync(owner);

        var added = await AddPasskeyAsync(owner, page, authenticator, "Laptop");
        added.Should().Be(HttpStatusCode.OK);
        var (_, security) = await owner.GetAsync("/auth/security");
        security.Should().Contain("Laptop").And.Contain("data-passkey-add");

        // Sign in on a different browser with nothing but the passkey.
        var visitor = host.Browser();
        var resolvedBefore = host.Resolver.Requests.Count;
        var token = await LoginTokenAsync(visitor);
        var (optionsResponse, options) = await visitor.PostAsync("/auth/passkey/login/options", Form(token, []));
        optionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var userHandle = await UserHandleAsync(host);
        var (login, loginBody) = await PostJsonAsync(visitor, "/auth/passkey/login?returnUrl=%2Fprobe", token, authenticator.Get(options, userHandle));
        login.StatusCode.Should().Be(HttpStatusCode.OK, loginBody + " loc=" + login.Headers.Location);
        loginBody.Should().Contain("/probe");
        visitor.Cookies.Should().ContainKey("flowledger.auth");
        host.Resolver.Requests.Count.Should().Be(resolvedBefore + 1);
        (await visitor.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Removing needs the password.
        var id = RemoveIdPattern().Match(security).Groups[1].Value;
        var (wrong, _) = await owner.PostAsync("/auth/security/passkeys/remove", Form(page, new() { ["id"] = id, ["password"] = "nope-nope-nope" }));
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (removed, _) = await owner.PostAsync("/auth/security/passkeys/remove", Form(page, new() { ["id"] = id, ["password"] = Password }));
        removed.StatusCode.Should().Be(HttpStatusCode.Redirect);

        // The removed passkey no longer works.
        var again = host.Browser();
        var t2 = await LoginTokenAsync(again);
        var (_, options2) = await again.PostAsync("/auth/passkey/login/options", Form(t2, []));
        var (gone, _) = await PostJsonAsync(again, "/auth/passkey/login", t2, authenticator.Get(options2, userHandle));
        gone.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Adding_a_passkey_needs_the_current_password()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var owner = host.Browser();
        await RegisterAndConfirmAsync(host, owner);
        var page = await SecurityPageAsync(owner);

        var (wrong, _) = await owner.PostAsync("/auth/security/passkeys/options", Form(page, new() { ["password"] = "nope-nope-nope" }));
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (empty, _) = await owner.PostAsync("/auth/security/passkeys/options", Form(page, []));
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_bad_signature_a_foreign_origin_a_missing_user_verification_and_a_missing_token_are_all_refused()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var authenticator = new VirtualAuthenticator(RpId, Origin);
        var owner = host.Browser();
        await RegisterAndConfirmAsync(host, owner);
        await AddPasskeyAsync(owner, await SecurityPageAsync(owner), authenticator, "Key");
        var userHandle = await UserHandleAsync(host);

        var visitor = host.Browser();
        var token = await LoginTokenAsync(visitor);
        var (_, options) = await visitor.PostAsync("/auth/passkey/login/options", Form(token, []));

        (await PostJsonAsync(visitor, "/auth/passkey/login", token, authenticator.Get(options, userHandle, corruptSignature: true))).Response.StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "bad signature");
        (await PostJsonAsync(visitor, "/auth/passkey/login", token, authenticator.Get(options, userHandle, originOverride: "https://evil.example"))).Response.StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "the origin must be the configured public origin");
        (await PostJsonAsync(visitor, "/auth/passkey/login", token, authenticator.Get(options, userHandle, userVerified: false))).Response.StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "user verification is required");
        (await visitor.PostAsync("/auth/passkey/login", new StringContent(authenticator.Get(options, userHandle), Encoding.UTF8, "application/json"))).Response.StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "no antiforgery token");
        visitor.Cookies.Should().NotContainKey("flowledger.auth");

        // Without the ceremony cookie (expired / never started) nothing verifies.
        var cold = host.Browser();
        var coldToken = await LoginTokenAsync(cold);
        (await PostJsonAsync(cold, "/auth/passkey/login", coldToken, authenticator.Get(options, userHandle))).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_locked_out_account_cannot_sign_in_with_a_passkey()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var authenticator = new VirtualAuthenticator(RpId, Origin);
        var owner = host.Browser();
        await RegisterAndConfirmAsync(host, owner);
        await AddPasskeyAsync(owner, await SecurityPageAsync(owner), authenticator, "Key");
        var userHandle = await UserHandleAsync(host);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await users.SetLockoutEndDateAsync((await users.FindByEmailAsync(Email))!, DateTimeOffset.UtcNow.AddMinutes(10));
        }

        var visitor = host.Browser();
        var token = await LoginTokenAsync(visitor);
        var (_, options) = await visitor.PostAsync("/auth/passkey/login/options", Form(token, []));
        (await PostJsonAsync(visitor, "/auth/passkey/login", token, authenticator.Get(options, userHandle))).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        visitor.Cookies.Should().NotContainKey("flowledger.auth");
    }

    [Fact]
    public async Task The_registration_endpoints_refuse_anonymous_visitors()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var anonymous = host.Browser();
        var (options, _) = await anonymous.PostAsync("/auth/security/passkeys/options", new FormUrlEncodedContent([]));
        options.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
        var (register, _) = await anonymous.PostAsync("/auth/security/passkeys", new StringContent("{}", Encoding.UTF8, "application/json"));
        register.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Unauthorized);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------------------------------

    private static async Task RegisterAndConfirmAsync(SignupTestHost host, TestBrowser browser)
    {
        await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = Email });
        var link = host.Email.Confirmations.Last(c => c.To == Email).Link;
        var query = System.Web.HttpUtility.ParseQueryString(link.Query);
        var (response, _) = await browser.PostFormAsync(link.PathAndQuery, "/auth/confirm-email", new() { ["uid"] = query["uid"]!, ["token"] = query["token"]!, ["password"] = Password });
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    private static async Task<Page> SecurityPageAsync(TestBrowser browser)
    {
        var (_, html) = await browser.GetAsync("/auth/security");
        return PageTokens(html);
    }

    private static async Task<Page> LoginTokenAsync(TestBrowser browser)
    {
        var (_, html) = await browser.GetAsync("/auth/login");
        return PageTokens(html);
    }

    private static Page PageTokens(string html)
    {
        var m = TokenPattern().Match(html);
        m.Success.Should().BeTrue("the page carries the antiforgery token for the script");
        return new Page(WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value));
    }

    private static FormUrlEncodedContent Form(Page page, Dictionary<string, string> extra)
    {
        var fields = new Dictionary<string, string>(extra) { [page.Field] = page.Token };
        return new FormUrlEncodedContent(fields);
    }

    private static Task<(HttpResponseMessage Response, string Body)> PostJsonAsync(TestBrowser browser, string url, Page page, string json) =>
        browser.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"), new() { ["RequestVerificationToken"] = page.Token });

    private static async Task<HttpStatusCode> AddPasskeyAsync(TestBrowser owner, Page page, VirtualAuthenticator authenticator, string name)
    {
        var (options, optionsBody) = await owner.PostAsync("/auth/security/passkeys/options", Form(page, new() { ["password"] = Password }));
        options.StatusCode.Should().Be(HttpStatusCode.OK, optionsBody);
        using var doc = JsonDocument.Parse(optionsBody);
        doc.RootElement.GetProperty("rp").GetProperty("id").GetString().Should().Be(RpId, "the relying party is the configured public origin, not the Host header");

        var credential = authenticator.Create(optionsBody);
        var body = $"{{\"name\":{JsonSerializer.Serialize(name)},\"credential\":{credential}}}";
        var (response, responseBody) = await PostJsonAsync(owner, "/auth/security/passkeys", page, body);
        responseBody.Should().BeEmpty();
        return response.StatusCode;
    }

    /// <summary>The account id as the authenticator stores it (base64url of its UTF-8 text): the WebAuthn user handle.</summary>
    private static async Task<string> UserHandleAsync(SignupTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByEmailAsync(Email))!;
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(user.Id.ToString("D")));
    }

    [GeneratedRegex("data-field=\"([^\"]+)\" data-token=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("name=\"id\" value=\"([^\"]+)\"")]
    private static partial Regex RemoveIdPattern();
}
