using System.Net;
using FlowLedger.Identity;
using FlowLedger.Web.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>Abuse controls of ADR 0022: the account email throttle, the CAPTCHA hook (Turnstile) and the signed-in password change.</summary>
public sealed class SignupAbuseTests
{
    private const string Password = "correct horse battery staple";
    private const string NewPassword = "another long passphrase 42";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Action<IServiceCollection> UseClock(ManualClock clock) => s =>
    {
        s.RemoveAll<TimeProvider>();
        s.AddSingleton<TimeProvider>(clock);
    };

    private static Dictionary<string, string?> Limits(int perAddress, int perIp, params (string Key, string Value)[] extra) =>
        SignupTestHost.Config("Open", false, [("Signup:Throttle:PerAddressPerHour", perAddress.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("Signup:Throttle:PerIpAddressPerHour", perIp.ToString(System.Globalization.CultureInfo.InvariantCulture)), .. extra]);

    // ── throttle: unit ──────────────────────────────────────────────────────────

    private static AccountEmailThrottle NewThrottle(ManualClock clock, int perAddress, int perIp) =>
        new(Options.Create(new SignupOptions { Throttle = new EmailThrottleOptions { PerAddressPerHour = perAddress, PerIpAddressPerHour = perIp } }),
            new InMemoryThrottleStore(clock, NullLogger<InMemoryThrottleStore>.Instance), NullLogger<AccountEmailThrottle>.Instance);

    [Fact]
    public async Task Per_address_limit_holds_for_an_hour_then_frees_up_without_any_sleeping()
    {
        var clock = new ManualClock(Start);
        var throttle = NewThrottle(clock, perAddress: 2, perIp: 0);

        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(10));
        (await throttle.TryAcquireAsync("A@Example.com", "2.2.2.2")).Should().BeTrue("the address is compared case-insensitively, whichever client asks");
        (await throttle.TryAcquireAsync("a@example.com", "3.3.3.3")).Should().BeFalse();
        (await throttle.TryAcquireAsync("other@example.com", "1.1.1.1")).Should().BeTrue("another address has its own budget");

        clock.Advance(TimeSpan.FromMinutes(49)); // 59 minutes after the first send
        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeFalse();
        clock.Advance(TimeSpan.FromMinutes(1)); // the first send leaves the window
        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeTrue();
        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeFalse("the second send is still inside the window");
    }

    [Fact]
    public async Task Per_ip_and_address_limit_stops_one_client_without_locking_the_address_for_everyone()
    {
        var clock = new ManualClock(Start);
        var throttle = NewThrottle(clock, perAddress: 5, perIp: 2);

        (await throttle.TryAcquireAsync("victim@example.com", "9.9.9.9")).Should().BeTrue();
        (await throttle.TryAcquireAsync("victim@example.com", "9.9.9.9")).Should().BeTrue();
        (await throttle.TryAcquireAsync("victim@example.com", "9.9.9.9")).Should().BeFalse("this client reached its pair limit");
        (await throttle.TryAcquireAsync("victim@example.com", "8.8.8.8")).Should().BeTrue("another client still has budget for the address");
        (await throttle.TryAcquireAsync("victim@example.com", "7.7.7.7")).Should().BeTrue();
        (await throttle.TryAcquireAsync("victim@example.com", "6.6.6.6")).Should().BeTrue("the fifth address-wide send; the refused attempt above used nothing");
        (await throttle.TryAcquireAsync("victim@example.com", "5.5.5.5")).Should().BeFalse("the address-wide cap of 5 per hour is used up, whichever client asks");

        clock.Advance(TimeSpan.FromHours(1));
        (await throttle.TryAcquireAsync("victim@example.com", "9.9.9.9")).Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_send_does_not_use_up_the_other_budget()
    {
        var clock = new ManualClock(Start);
        var throttle = NewThrottle(clock, perAddress: 2, perIp: 1);

        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeTrue();
        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeFalse("pair limit");
        (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeFalse("still the pair limit, not the address budget being spent by refusals");
        (await throttle.TryAcquireAsync("a@example.com", "2.2.2.2")).Should().BeTrue("one address slot is left");
    }

    [Fact]
    public async Task Zero_disables_a_limit()
    {
        var throttle = NewThrottle(new ManualClock(Start), perAddress: 0, perIp: 0);

        for (var i = 0; i < 50; i++)
        {
            (await throttle.TryAcquireAsync("a@example.com", "1.1.1.1")).Should().BeTrue();
        }
    }

    // ── throttle: through the real endpoints ────────────────────────────────────

    [Fact]
    public async Task Registering_the_same_address_over_and_over_sends_a_capped_number_of_emails_and_answers_identically()
    {
        var clock = new ManualClock(Start);
        await using var host = await SignupTestHost.StartAsync(Limits(perAddress: 2, perIp: 0), UseClock(clock));

        var bodies = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var (response, body) = await host.Browser().PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com" });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            bodies.Add(body);
        }

        bodies.Select(Strip).Distinct().Should().ContainSingle("a throttled request must look exactly like an accepted one");
        host.Email.Confirmations.Should().HaveCount(2);

        clock.Advance(TimeSpan.FromMinutes(61));
        await host.Browser().PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com" });
        host.Email.Confirmations.Should().HaveCount(3, "the window moved on");
    }

    [Fact]
    public async Task One_client_cannot_mail_bomb_an_address_through_the_forgot_password_form()
    {
        var clock = new ManualClock(Start);
        await using var host = await SignupTestHost.StartAsync(Limits(perAddress: 10, perIp: 2), UseClock(clock)); // the confirmation email already used one of the two
        await RegisterAndConfirmAsync(host, "victim@example.com");

        var texts = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var (response, body) = await host.Browser().PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "victim@example.com" });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            texts.Add(body);
        }

        host.Email.Resets.Should().HaveCount(1);
        texts.Select(Strip).Distinct().Should().ContainSingle();
        var (_, unknown) = await host.Browser().PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "nobody@example.com" });
        Strip(unknown).Should().Be(Strip(texts[0]), "an unknown address gets the same page as a throttled one");
    }

    // ── CAPTCHA ─────────────────────────────────────────────────────────────────

    private static Dictionary<string, string?> TurnstileConfig() => SignupTestHost.Config("Open", false,
        ("Signup:Captcha:Provider", "turnstile"), ("Signup:Captcha:SiteKey", "site-key-123"), ("Signup:Captcha:SecretKey", "secret-key-456"));

    private static Action<IServiceCollection> UseFakeCaptcha(FakeCaptchaVerifier fake) => s =>
    {
        s.RemoveAll<ICaptchaVerifier>();
        s.AddSingleton<ICaptchaVerifier>(fake);
    };

    [Fact]
    public async Task With_turnstile_the_forms_render_the_widget_and_never_the_secret()
    {
        await using var host = await SignupTestHost.StartAsync(TurnstileConfig(), UseFakeCaptcha(new FakeCaptchaVerifier()));

        foreach (var url in new[] { "/auth/register", "/auth/forgot-password" })
        {
            var (_, body) = await host.Browser().GetAsync(url);
            body.Should().Contain("class=\"cf-turnstile\"").And.Contain("data-sitekey=\"site-key-123\"").And.Contain(AccountPagesScript).And.NotContain("secret-key-456");
        }
    }

    private const string AccountPagesScript = "https://challenges.cloudflare.com/turnstile/v0/api.js";

    [Fact]
    public async Task Register_requires_a_verified_captcha_and_sends_nothing_otherwise()
    {
        var fake = new FakeCaptchaVerifier();
        await using var host = await SignupTestHost.StartAsync(TurnstileConfig(), UseFakeCaptcha(fake));

        var (missing, missingBody) = await host.Browser().PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "sam@example.com" });
        var (bad, _) = await host.Browser().PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "sam@example.com", ["cf-turnstile-response"] = "forged" });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingBody.Should().Contain("verification");
        host.Email.Confirmations.Should().BeEmpty();

        var (ok, okBody) = await host.Browser().PostFormAsync("/auth/register", "/auth/register",
            new() { ["email"] = "sam@example.com", ["cf-turnstile-response"] = FakeCaptchaVerifier.GoodToken });
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        okBody.Should().Contain("Check your email");
        host.Email.Confirmations.Should().ContainSingle();
        fake.Calls.Should().HaveCount(3);
    }

    [Fact]
    public async Task Forgot_password_requires_a_verified_captcha_and_the_failure_reveals_nothing_about_the_address()
    {
        await using var host = await SignupTestHost.StartAsync(TurnstileConfig(), UseFakeCaptcha(new FakeCaptchaVerifier()));
        await RegisterAndConfirmAsync(host, "sam@example.com", FakeCaptchaVerifier.GoodToken);

        var (knownFail, knownBody) = await host.Browser().PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "sam@example.com" });
        var (unknownFail, unknownBody) = await host.Browser().PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "nobody@example.com" });
        knownFail.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknownFail.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Strip(knownBody).Should().Be(Strip(unknownBody)).And.Contain("verification");
        host.Email.Resets.Should().BeEmpty();

        var (ok, _) = await host.Browser().PostFormAsync("/auth/forgot-password", "/auth/forgot-password",
            new() { ["email"] = "sam@example.com", ["cf-turnstile-response"] = FakeCaptchaVerifier.GoodToken });
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Email.Resets.Should().ContainSingle();
    }

    [Fact]
    public async Task With_provider_none_nothing_changes_no_widget_and_the_verifier_is_never_asked()
    {
        var fake = new FakeCaptchaVerifier();
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"), UseFakeCaptcha(fake));

        var (_, page) = await host.Browser().GetAsync("/auth/register");
        page.Should().NotContain("cf-turnstile").And.NotContain("challenges.cloudflare.com");
        var (response, _) = await host.Browser().PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "sam@example.com" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Email.Confirmations.Should().ContainSingle();
        fake.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_asks_for_the_captcha_only_when_OnLogin_is_set()
    {
        var fake = new FakeCaptchaVerifier();
        await using var off = await SignupTestHost.StartAsync(TurnstileConfig(), UseFakeCaptcha(fake));
        var (_, offPage) = await off.Browser().GetAsync("/auth/login");
        offPage.Should().NotContain("cf-turnstile");

        var on = TurnstileConfig();
        on["Signup:Captcha:OnLogin"] = "true";
        await using var host = await SignupTestHost.StartAsync(on, UseFakeCaptcha(fake));
        var (_, page) = await host.Browser().GetAsync("/auth/login");
        page.Should().Contain("class=\"cf-turnstile\"").And.Contain("data-sitekey=\"site-key-123\"").And.NotContain("secret-key-456");
    }

    [Fact]
    public async Task Login_with_OnLogin_rejects_a_missing_or_forged_token_before_checking_the_password()
    {
        var fake = new FakeCaptchaVerifier();
        var cfg = TurnstileConfig();
        cfg["Signup:Captcha:OnLogin"] = "true";
        await using var host = await SignupTestHost.StartAsync(cfg, UseFakeCaptcha(fake));
        await RegisterAndConfirmAsync(host, "sam@example.com", FakeCaptchaVerifier.GoodToken);

        var creds = new Dictionary<string, string> { ["email"] = "sam@example.com", ["password"] = Password };
        var (missing, missingBody) = await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new(creds));
        var (forged, _) = await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new(creds) { ["cf-turnstile-response"] = "forged" });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingBody.Should().Contain("verification").And.Contain("cf-turnstile");

        var (ok, _) = await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new(creds) { ["cf-turnstile-response"] = FakeCaptchaVerifier.GoodToken });
        ok.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Login_never_asks_the_verifier_without_OnLogin()
    {
        var fake = new FakeCaptchaVerifier();
        await using var host = await SignupTestHost.StartAsync(TurnstileConfig(), UseFakeCaptcha(fake));
        await RegisterAndConfirmAsync(host, "sam@example.com", FakeCaptchaVerifier.GoodToken);
        var calls = fake.Calls.Count;

        var (ok, _) = await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "sam@example.com", ["password"] = Password });
        ok.StatusCode.Should().Be(HttpStatusCode.Redirect);
        fake.Calls.Should().HaveCount(calls);
    }

    [Theory]
    [InlineData("recaptcha", null, null)]
    [InlineData("turnstile", null, "secret")]
    [InlineData("turnstile", "site", null)]
    public async Task A_bad_captcha_configuration_fails_startup(string provider, string? siteKey, string? secret)
    {
        var cfg = SignupTestHost.Config("Open", false, ("Signup:Captcha:Provider", provider));
        if (siteKey is not null)
        {
            cfg["Signup:Captcha:SiteKey"] = siteKey;
        }

        if (secret is not null)
        {
            cfg["Signup:Captcha:SecretKey"] = secret;
        }

        await FluentActions.Awaiting(() => SignupTestHost.StartAsync(cfg)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Signup:Captcha*");
    }

    [Fact]
    public void The_csp_allows_the_turnstile_origin_only_when_a_widget_is_on_the_page()
    {
        SecurityHeaders.BuildCsp("n").Should().NotContain("challenges.cloudflare.com");
        SecurityHeaders.BuildCsp("n", turnstile: false).Should().Be(SecurityHeaders.BuildCsp("n"));

        var csp = SecurityHeaders.BuildCsp("n", turnstile: true);
        csp.Should().Contain("script-src 'self' 'nonce-n' https://challenges.cloudflare.com").And.Contain("frame-src https://challenges.cloudflare.com")
            .And.Contain("connect-src 'self' https://challenges.cloudflare.com").And.Contain("frame-ancestors 'none'");
    }

    // ── Turnstile verifier ──────────────────────────────────────────────────────

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(Uri? Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return await respond(request);
        }
    }

    private static (TurnstileCaptchaVerifier Verifier, StubHandler Handler) NewVerifier(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var handler = new StubHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://challenges.cloudflare.com/") };
        var options = Options.Create(new SignupOptions { Captcha = new CaptchaOptions { Provider = "turnstile", SiteKey = "s", SecretKey = "the-secret" } });
        return (new TurnstileCaptchaVerifier(http, options, NullLogger<TurnstileCaptchaVerifier>.Instance), handler);
    }

    private static Task<HttpResponseMessage> Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });

    [Fact]
    public async Task Turnstile_posts_secret_token_and_ip_and_accepts_only_success_true()
    {
        var (verifier, handler) = NewVerifier(_ => Json("""{"success":true,"challenge_ts":"2026-01-01T00:00:00Z"}"""));

        (await verifier.VerifyAsync("tok", "203.0.113.9")).Should().BeTrue();

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Uri!.ToString().Should().Be("https://challenges.cloudflare.com/turnstile/v0/siteverify");
        request.Body.Should().Contain("secret=the-secret").And.Contain("response=tok").And.Contain("remoteip=203.0.113.9");

        var (rejecting, _) = NewVerifier(_ => Json("""{"success":false,"error-codes":["invalid-input-response"]}"""));
        (await rejecting.VerifyAsync("tok", null)).Should().BeFalse();
    }

    [Fact]
    public async Task Turnstile_fails_closed_on_errors_and_never_calls_out_for_an_empty_or_huge_token()
    {
        var (serverError, _) = NewVerifier(_ => Json("{}", HttpStatusCode.InternalServerError));
        (await serverError.VerifyAsync("tok", null)).Should().BeFalse();

        var (garbage, _) = NewVerifier(_ => Json("<html>not json</html>"));
        (await garbage.VerifyAsync("tok", null)).Should().BeFalse();

        var (down, _) = NewVerifier(_ => throw new HttpRequestException("network down"));
        (await down.VerifyAsync("tok", null)).Should().BeFalse();

        var (none, handler) = NewVerifier(_ => Json("""{"success":true}"""));
        (await none.VerifyAsync(null, null)).Should().BeFalse();
        (await none.VerifyAsync("  ", null)).Should().BeFalse();
        (await none.VerifyAsync(new string('x', TurnstileCaptchaVerifier.MaxTokenLength + 1), null)).Should().BeFalse();
        handler.Requests.Should().BeEmpty();
    }

    // ── password change for signed-in local users ───────────────────────────────

    [Fact]
    public async Task Changing_the_password_needs_the_current_one_rotates_the_stamp_and_ends_other_sessions()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"), configure: null, "pwned-password-1");
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, "sam@example.com", browser: browser);
        var otherDevice = host.Browser();
        (await otherDevice.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "sam@example.com", ["password"] = Password })).Response
            .StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await otherDevice.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stampBefore = await StampAsync(host, "sam@example.com");

        (await browser.GetAsync("/auth/change-password")).Body.Should().Contain("Current password");

        var (wrong, wrongBody) = await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = "not-my-password", ["password"] = NewPassword });
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongBody.Should().Contain("current password is incorrect");

        var (breached, breachedBody) = await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = Password, ["password"] = "pwned-password-1" });
        breached.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        breachedBody.Should().Contain("data breach", "the breach check is reused");

        var (same, _) = await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = Password, ["password"] = Password });
        same.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StampAsync(host, "sam@example.com")).Should().Be(stampBefore, "no failed attempt changes the account");

        var (ok, _) = await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = Password, ["password"] = NewPassword });
        ok.StatusCode.Should().Be(HttpStatusCode.Redirect);
        ok.Headers.Location!.OriginalString.Should().Be("/auth/login?notice=passwordchanged");
        (await StampAsync(host, "sam@example.com")).Should().NotBe(stampBefore);

        (await otherDevice.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.Redirect, "the rotated stamp ends the other session");
        (await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "sam@example.com", ["password"] = Password })).Response
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "sam@example.com", ["password"] = NewPassword })).Response
            .StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Repeated_wrong_current_passwords_lock_the_account_and_a_signed_out_visitor_cannot_reach_the_page()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, "sam@example.com", browser: browser);

        for (var i = 0; i < 5; i++)
        {
            await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = "wrong-password-1", ["password"] = NewPassword });
        }

        var (locked, body) = await browser.PostFormAsync("/auth/change-password", "/auth/change-password", new() { ["currentPassword"] = Password, ["password"] = NewPassword });
        locked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("Too many failed attempts");

        var anonymous = await host.Browser().GetAsync("/auth/change-password");
        anonymous.Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        anonymous.Response.Headers.Location!.OriginalString.Should().Contain("/auth/login");
        (await host.RawClient().PostAsync("/auth/change-password", new FormUrlEncodedContent(new Dictionary<string, string> { ["currentPassword"] = Password, ["password"] = NewPassword })))
            .StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>The page without its per-request antiforgery inputs, so two answers can be compared.</summary>
    private static string Strip(string html) => System.Text.RegularExpressions.Regex.Replace(html, "<input type=\"hidden\"[^>]*>", string.Empty);

    private static async Task<string> StampAsync(SignupTestHost host, string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return (await users.FindByEmailAsync(email))!.SecurityStamp!;
    }

    private static async Task RegisterAndConfirmAsync(SignupTestHost host, string email, string? captchaToken = null, TestBrowser? browser = null)
    {
        browser ??= host.Browser();
        var fields = new Dictionary<string, string> { ["email"] = email };
        if (captchaToken is not null)
        {
            fields["cf-turnstile-response"] = captchaToken;
        }

        await browser.PostFormAsync("/auth/register", "/auth/register", fields);
        var link = host.Email.Confirmations.Last(c => c.To == email).Link;
        var query = System.Web.HttpUtility.ParseQueryString(link.Query);
        var (response, _) = await browser.PostFormAsync(link.PathAndQuery, "/auth/confirm-email", new() { ["uid"] = query["uid"]!, ["token"] = query["token"]!, ["password"] = Password });
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }
}
