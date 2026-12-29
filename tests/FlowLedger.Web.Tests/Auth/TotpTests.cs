using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FlowLedger.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>#313: TOTP second factor for local accounts. Enrolment is behind <c>Signup:Mfa:Totp</c>; an enrolled account is challenged regardless of it.</summary>
public sealed partial class TotpTests
{
    private const string Password = "correct horse battery staple";
    private const string Email = "mfa@example.com";

    private static Dictionary<string, string?> OnConfig() => SignupTestHost.Config("Open", oidc: false, ("Signup:Mfa:Totp", "true"));

    [Fact]
    public async Task Flag_off_has_no_enrolment_routes_but_the_security_page_and_second_step_exist()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser);

        (await browser.GetAsync("/auth/security/totp")).Response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var (page, body) = await browser.GetAsync("/auth/security");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("not available on this server").And.NotContain("Set up authenticator app");
        host.RoutePatterns.Should().Contain("/auth/local/mfa").And.NotContain("/auth/security/totp/enable");
    }

    [Fact]
    public async Task Enrolling_keeps_the_current_session_and_shows_recovery_codes_once()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser);

        var (_, enrol) = await browser.GetAsync("/auth/security/totp");
        var key = KeyFrom(enrol);
        // Creating the key rotated the security stamp; the cookie was re-issued, so the session is still good.
        (await browser.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var (bad, badBody) = await browser.PostFormAsync("/auth/security/totp", "/auth/security/totp/enable", new() { ["password"] = Password, ["code"] = "000000" });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badBody.Should().Contain("code is not correct").And.Contain("Set up authenticator app");

        var (wrongPassword, _) = await browser.PostFormAsync("/auth/security/totp", "/auth/security/totp/enable", new() { ["password"] = "nope-nope-nope", ["code"] = CodeFor(key) });
        wrongPassword.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var (ok, okBody) = await browser.PostFormAsync("/auth/security/totp", "/auth/security/totp/enable", new() { ["password"] = Password, ["code"] = CodeFor(key) });
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        ok.Headers.CacheControl!.NoStore.Should().BeTrue();
        RecoveryCodePattern().Matches(okBody).Count.Should().Be(LocalAccountService.RecoveryCodeCount);

        (await browser.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK, "enabling must not sign out the session that enabled it");
        var (_, security) = await browser.GetAsync("/auth/security");
        security.Should().Contain("Authenticator app: <strong>on</strong>").And.Contain($"Recovery codes left: {LocalAccountService.RecoveryCodeCount}");

        // Enrolling twice is refused (it would replace the secret).
        var (again, _) = await browser.GetAsync("/auth/security/totp");
        again.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task An_enrolled_account_needs_the_code_after_the_password_and_the_ledger_is_not_touched_before_it()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var key = await EnrolAsync(host);
        var resolvedBefore = host.Resolver.Requests.Count;

        var visitor = host.Browser();
        var (step1, step1Body) = await visitor.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = Email, ["password"] = Password, ["returnUrl"] = "/probe" });
        step1.StatusCode.Should().Be(HttpStatusCode.OK);
        step1Body.Should().Contain("Two-step verification");
        visitor.Cookies.Should().NotContainKey("flowledger.auth");
        host.Resolver.Requests.Count.Should().Be(resolvedBefore, "a half-signed-in account never reaches the tenant mapping");
        var ticket = TicketFrom(step1Body);

        var (wrong, wrongBody) = await visitor.PostFormAsync("/auth/login", "/auth/local/mfa", new() { ["ticket"] = ticket, ["code"] = "123456", ["returnUrl"] = "/probe" });
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongBody.Should().Contain("not correct").And.Contain("name=\"ticket\"");
        visitor.Cookies.Should().NotContainKey("flowledger.auth");

        var (done, _) = await visitor.PostFormAsync("/auth/login", "/auth/local/mfa", new() { ["ticket"] = ticket, ["code"] = CodeFor(key), ["returnUrl"] = "/probe" });
        done.StatusCode.Should().Be(HttpStatusCode.Redirect);
        done.Headers.Location!.OriginalString.Should().Be("/probe");
        visitor.Cookies.Should().ContainKey("flowledger.auth");
        host.Resolver.Requests.Count.Should().Be(resolvedBefore + 1);
        (await visitor.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_recovery_code_signs_in_once_and_is_then_spent()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var (_, recovery) = await EnrolWithCodesAsync(host);

        var first = await SignInWithCodeAsync(host, recovery[0]);
        first.Response.StatusCode.Should().Be(HttpStatusCode.Redirect);

        var second = await SignInWithCodeAsync(host, recovery[0]);
        second.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        second.Browser.Cookies.Should().NotContainKey("flowledger.auth");
    }

    [Fact]
    public async Task A_recovery_code_holding_exactly_six_digits_is_still_read_as_a_recovery_code()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        await EnrolAsync(host);

        const string Tricky = "ab12c-34d56"; // six digit characters among letters: must not be mistaken for an authenticator code
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(Email))!;
            await ((IUserTwoFactorRecoveryCodeStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>()).ReplaceCodesAsync(user, [Tricky], default);
            await users.UpdateAsync(user); // the EF store only queues the token change; this saves it
        }

        var signedIn = await SignInWithCodeAsync(host, Tricky);
        signedIn.Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Wrong_codes_count_towards_the_lockout_so_the_right_code_is_refused_afterwards()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var key = await EnrolAsync(host);

        // Straight at the service: five HTTP round trips would trip the per-IP limiter, which is not what is under test.
        await using var scope = host.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<LocalAccountService>();
        var step1 = await accounts.LoginAsync(Email, Password);
        step1.Outcome.Should().Be(LoginOutcome.MfaRequired);

        for (var i = 0; i < 4; i++)
        {
            (await accounts.CompleteMfaAsync(step1.MfaTicket, "111111")).Outcome.Should().Be(LoginOutcome.InvalidCredentials);
        }

        (await accounts.CompleteMfaAsync(step1.MfaTicket, "111111")).Outcome.Should().Be(LoginOutcome.LockedOut);
        var refused = await accounts.CompleteMfaAsync(step1.MfaTicket, CodeFor(key));
        refused.Outcome.Should().Be(LoginOutcome.LockedOut, "a locked account refuses even the right code");
        refused.Identity.Should().BeNull();
    }

    [Fact]
    public async Task Turning_the_flag_off_later_does_not_downgrade_an_enrolled_account()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        await EnrolAsync(host);
        host.Services.GetRequiredService<IOptions<SignupOptions>>().Value.Mfa.Totp = false;

        var visitor = host.Browser();
        var (step1, body) = await visitor.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = Email, ["password"] = Password });
        step1.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("Two-step verification");
        visitor.Cookies.Should().NotContainKey("flowledger.auth");
    }

    [Fact]
    public async Task A_bad_or_stale_ticket_sends_the_user_back_to_the_password_step()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var key = await EnrolAsync(host);

        var visitor = host.Browser();
        var (_, step1) = await visitor.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = Email, ["password"] = Password });
        var ticket = TicketFrom(step1);

        var (tampered, tamperedBody) = await visitor.PostFormAsync("/auth/login", "/auth/local/mfa", new() { ["ticket"] = ticket[..^4] + "AAAA", ["code"] = CodeFor(key) });
        tampered.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        tamperedBody.Should().Contain("expired").And.Contain("name=\"password\"");

        // A password reset between the two steps rotates the stamp and voids the ticket.
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        await users.UpdateSecurityStampAsync((await users.FindByEmailAsync(Email))!);
        var (stale, _) = await visitor.PostFormAsync("/auth/login", "/auth/local/mfa", new() { ["ticket"] = ticket, ["code"] = CodeFor(key) });
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        visitor.Cookies.Should().NotContainKey("flowledger.auth");
    }

    [Fact]
    public async Task Turning_it_off_needs_the_password_and_a_code_and_restores_password_only_sign_in()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var (browser, _, key) = await EnrolSignedInAsync(host);

        var (noCode, _) = await browser.PostFormAsync("/auth/security", "/auth/security/totp/disable", new() { ["password"] = Password, ["code"] = "000000" });
        noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (noPassword, _) = await browser.PostFormAsync("/auth/security", "/auth/security/totp/disable", new() { ["password"] = "nope-nope-nope", ["code"] = CodeFor(key) });
        noPassword.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var (off, _) = await browser.PostFormAsync("/auth/security", "/auth/security/totp/disable", new() { ["password"] = Password, ["code"] = CodeFor(key) });
        off.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await browser.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var visitor = host.Browser();
        var (login, _) = await visitor.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = Email, ["password"] = Password });
        login.StatusCode.Should().Be(HttpStatusCode.Redirect, "no second factor any more");
    }

    [Fact]
    public async Task The_security_pages_need_a_local_signed_in_session()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var anonymous = host.Browser();
        (await anonymous.GetAsync("/auth/security")).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await anonymous.GetAsync("/auth/security/totp")).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public void Otpauth_uri_and_key_formatting_are_what_authenticator_apps_expect()
    {
        LocalAccountService.FormatKey("ABCDEFGHIJ").Should().Be("abcd efgh ij");
        LocalAccountService.BuildOtpAuthUri("Flow Ledger", "a+b@example.com", "ABCDEFGH").AbsoluteUri
            .Should().Be("otpauth://totp/Flow%20Ledger:a%2Bb%40example.com?secret=ABCDEFGH&issuer=Flow%20Ledger&digits=6");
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

    [Fact]
    public async Task Reauthentication_for_account_deletion_needs_the_password_and_only_enrolled_accounts_also_a_code()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser);
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        var userId = (await users.FindByEmailAsync(Email))!.Id;
        var accounts = scope.ServiceProvider.GetRequiredService<LocalAccountService>();

        (await accounts.ReauthenticateAsync(userId, "wrong-wrong-wrong", null)).Outcome.Should().Be(MfaChangeOutcome.InvalidPassword);
        (await accounts.ReauthenticateAsync(userId, null, null)).Outcome.Should().Be(MfaChangeOutcome.InvalidPassword);
        (await accounts.ReauthenticateAsync(userId, Password, null)).Outcome.Should().Be(MfaChangeOutcome.Succeeded, "no second factor is enrolled");
        (await accounts.ReauthenticateAsync(Guid.NewGuid(), Password, null)).Outcome.Should().Be(MfaChangeOutcome.NotAvailable, "no local account, nothing to confirm");

        var (_, enrol) = await browser.GetAsync("/auth/security/totp");
        var key = KeyFrom(enrol);
        await browser.PostFormAsync("/auth/security/totp", "/auth/security/totp/enable", new() { ["password"] = Password, ["code"] = CodeFor(key) });

        await using var fresh = host.Services.CreateAsyncScope(); // the first scope still tracks the pre-enrolment user row
        accounts = fresh.ServiceProvider.GetRequiredService<LocalAccountService>();
        (await accounts.ReauthenticateAsync(userId, Password, null)).Outcome.Should().Be(MfaChangeOutcome.InvalidCode, "an enrolled account must also give a code");
        (await accounts.ReauthenticateAsync(userId, Password, "000000")).Outcome.Should().Be(MfaChangeOutcome.InvalidCode);
        (await accounts.ReauthenticateAsync(userId, Password, CodeFor(key))).Outcome.Should().Be(MfaChangeOutcome.Succeeded);
    }

    [Fact]
    public async Task Reauthentication_reads_fresh_state_each_time_so_a_lockout_from_another_scope_is_honoured()
    {
        await using var host = await SignupTestHost.StartAsync(OnConfig());
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser);
        Guid userId;
        await using (var lookup = host.Services.CreateAsyncScope())
        {
            userId = (await lookup.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>().FindByEmailAsync(Email))!.Id;
        }

        async Task<MfaChangeOutcome> AttemptAsync(string password)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<LocalAccountService>().ReauthenticateAsync(userId, password, null)).Outcome;
        }

        (await AttemptAsync(Password)).Should().Be(MfaChangeOutcome.Succeeded);
        for (var i = 0; i < 5; i++)
        {
            await AttemptAsync("wrong-wrong-wrong");
        }

        (await AttemptAsync(Password)).Should().Be(MfaChangeOutcome.LockedOut, "wrong answers from earlier scopes lock the account, and the right password no longer passes");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(299, true)]
    [InlineData(301, false)]
    [InlineData(-3600, false)]
    public void Only_a_session_that_began_in_the_last_few_minutes_counts_as_a_fresh_sign_in(int ageSeconds, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("fl_session_start", now.AddSeconds(-ageSeconds).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))], "test"));

        FlowLedger.Web.Auth.SessionClaims.IsFreshSignIn(user, now).Should().Be(expected);
    }

    [Fact]
    public void A_session_without_a_start_stamp_is_never_fresh()
    {
        FlowLedger.Web.Auth.SessionClaims.IsFreshSignIn(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test")), DateTimeOffset.UtcNow).Should().BeFalse();
        FlowLedger.Web.Auth.SessionClaims.IsFreshSignIn(null, DateTimeOffset.UtcNow).Should().BeFalse();
    }

    private static async Task<(TestBrowser Browser, IReadOnlyList<string> Recovery, string Key)> EnrolSignedInAsync(SignupTestHost host)
    {
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser);
        var (_, enrol) = await browser.GetAsync("/auth/security/totp");
        var key = KeyFrom(enrol);
        var (ok, body) = await browser.PostFormAsync("/auth/security/totp", "/auth/security/totp/enable", new() { ["password"] = Password, ["code"] = CodeFor(key) });
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        return (browser, RecoveryCodePattern().Matches(body).Select(m => m.Groups[1].Value).ToList(), key);
    }

    private static async Task<string> EnrolAsync(SignupTestHost host) => (await EnrolSignedInAsync(host)).Key;

    private static async Task<(string Key, IReadOnlyList<string> Recovery)> EnrolWithCodesAsync(SignupTestHost host)
    {
        var (_, recovery, key) = await EnrolSignedInAsync(host);
        return (key, recovery);
    }

    private static async Task<(HttpResponseMessage Response, TestBrowser Browser)> SignInWithCodeAsync(SignupTestHost host, string code)
    {
        var visitor = host.Browser();
        var (_, step1) = await visitor.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = Email, ["password"] = Password });
        var (response, _) = await visitor.PostFormAsync("/auth/login", "/auth/local/mfa", new() { ["ticket"] = TicketFrom(step1), ["code"] = code, ["returnUrl"] = "/" });
        return (response, visitor);
    }

    private static string KeyFrom(string enrolPage)
    {
        var m = KeyPattern().Match(enrolPage);
        m.Success.Should().BeTrue("the enrolment page shows the setup key");
        return m.Groups[1].Value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
    }

    private static string TicketFrom(string mfaPage)
    {
        var m = TicketPattern().Match(mfaPage);
        m.Success.Should().BeTrue("the second step carries the ticket");
        return WebUtility.HtmlDecode(m.Groups[1].Value);
    }

    /// <summary>RFC 6238 (HMAC-SHA1, 30 second step, 6 digits) for the current time: the authenticator app, in a few lines.</summary>
#pragma warning disable CA5350 // RFC 6238 mandates HMAC-SHA1; this is the test double of an authenticator app.
    private static string CodeFor(string base32Key)
    {
        var key = Base32Decode(base32Key);
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(key, counter);
        var offset = hash[^1] & 0xF;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

#pragma warning restore CA5350

    private static byte[] Base32Decode(string text)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var c in text.TrimEnd('='))
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xFF));
            }
        }

        return [.. bytes];
    }

    [GeneratedRegex("<code>([a-z2-7 ]{20,})</code>")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("name=\"ticket\" value=\"([^\"]+)\"")]
    private static partial Regex TicketPattern();

    [GeneratedRegex("<li><code>([^<]+)</code></li>")]
    private static partial Regex RecoveryCodePattern();
}
