using System.Net;
using FlowLedger.Identity;
using FlowLedger.Web.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>ADR 0022: the default (Closed) install is untouched; when sign-up is on the FlowLedger login page, local accounts and providers appear.</summary>
public sealed class SignupFlowTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task Closed_mode_changes_nothing_default_challenge_stays_oidc_and_no_account_routes_or_services_exist()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true));

        host.Oidc.SignupEnabled.Should().BeFalse();
        var schemes = host.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        schemes.DefaultChallengeScheme.Should().Be(OpenIdConnectDefaults.AuthenticationScheme);
        host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme)
            .LoginPath.Value.Should().NotBe("/auth/login", "the cookie handler keeps its default; unauthenticated users go straight to the OIDC challenge");

        host.Services.GetService<LocalAccountService>().Should().BeNull("no identity store exists unless sign-up is on");
        host.Services.GetService<IdentityStoreDbContext>().Should().BeNull();
        host.Services.GetService<EnabledExternalProviders>().Should().BeNull();
        host.RoutePatterns.Should().Contain("/auth/login").And.NotContain(p => p.StartsWith("/auth/register", StringComparison.Ordinal));
        host.RoutePatterns.Should().NotContain(p => p.Contains("external", StringComparison.Ordinal) || p.Contains("local", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unset_mode_is_closed_even_with_provider_credentials_present()
    {
        var cfg = SignupTestHost.Config("", oidc: true, ("Auth:External:Google:ClientId", "id"), ("Auth:External:Google:ClientSecret", "secret"));
        await using var host = await SignupTestHost.StartAsync(cfg);

        host.Oidc.SignupEnabled.Should().BeFalse();
        host.Services.GetService<EnabledExternalProviders>().Should().BeNull();
        (await host.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).Select(s => s.Name).Should().NotContain("Google");
    }

    [Fact]
    public async Task Invalid_mode_fails_startup() =>
        await FluentActions.Awaiting(() => SignupTestHost.StartAsync(SignupTestHost.Config("Wide")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*Signup:Mode*");

    [Fact]
    public async Task Open_mode_makes_the_cookie_the_default_challenge_with_the_flowledger_login_page()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open", oidc: true));

        var schemes = host.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        schemes.DefaultChallengeScheme.Should().Be(CookieAuthenticationDefaults.AuthenticationScheme);
        host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme)
            .LoginPath.Value.Should().Be("/auth/login");

        var (response, _) = await host.Browser().GetAsync("/probe");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().StartWith("http://localhost/auth/login?returnUrl=%2Fprobe");
    }

    [Fact]
    public async Task Local_only_install_without_oidc_is_a_working_sign_in_configuration()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));

        host.Oidc.Enabled.Should().BeFalse();
        host.Oidc.SignInEnabled.Should().BeTrue();
        host.Oidc.ShowsOidcOn("localhost").Should().BeFalse();
        var (response, body) = await host.Browser().GetAsync("/auth/login");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Contain("Sign in").And.NotContain("/auth/oidc");
    }

    [Fact]
    public async Task Register_then_choose_a_password_via_the_link_signs_in_with_the_shared_cookie_and_a_guid_subject()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var browser = host.Browser();

        var (register, registerBody) = await browser.PostFormAsync("/auth/register", "/auth/register",
            new() { ["email"] = "Sam@Example.com", ["displayName"] = "Sam", ["returnUrl"] = "/" });
        register.StatusCode.Should().Be(HttpStatusCode.OK);
        registerBody.Should().Contain("Check your email").And.NotContain("name=\"password\"");
        var link = host.Email.Confirmations.Should().ContainSingle().Subject.Link;
        link.Host.Should().Be("localhost");

        // Nothing can sign in yet: the account has no password until the link is redeemed.
        var (early, _) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "Sam@Example.com", ["password"] = Password });
        early.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        host.Resolver.Requests.Should().BeEmpty();

        // Opening the link only shows the step; a scanner's GET does not use the link up.
        var (page, pageBody) = await browser.GetAsync(link.PathAndQuery);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        pageBody.Should().Contain("Choose a password");
        (await browser.GetAsync(link.PathAndQuery)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var (confirm, _) = await ConfirmAsync(browser, link, Password);
        confirm.StatusCode.Should().Be(HttpStatusCode.Redirect);
        browser.Cookies.Should().ContainKey("flowledger.auth");

        var resolved = host.Resolver.Requests.Should().ContainSingle().Subject;
        resolved.Issuer.Should().Be("flowledger-local");
        Guid.TryParse(resolved.Subject, out _).Should().BeTrue("the subject is a random GUID, never the email");
        resolved.Email.Should().Be("Sam@Example.com");
        resolved.EmailVerified.Should().BeTrue();
        resolved.AllowProvisioning.Should().BeTrue("Open mode");

        var (_, claims) = await browser.GetAsync("/probe");
        claims.Should().Contain("fl_tenant=").And.Contain("fl_user=").And.Contain("fl_session_start=").And.Contain("fl_login_source=local").And.Contain("fl_stamp=");

        // Later sign-ins use the normal login form.
        var again = host.Browser();
        var (login, _) = await again.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "sam@example.com", ["password"] = Password, ["returnUrl"] = "/probe" });
        login.StatusCode.Should().Be(HttpStatusCode.Redirect);
        login.Headers.Location!.OriginalString.Should().Be("/probe");
    }
    [Fact]
    public async Task Login_failures_are_uniform_and_lock_the_account_after_repeated_wrong_passwords()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        await RegisterAndConfirmAsync(host, host.Browser(), "lock@example.com");
        var browser = host.Browser(); // a signed-out visitor: the login page redirects a signed-in one
        var resolvedBefore = host.Resolver.Requests.Count;

        var (unknown, unknownBody) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "nobody@example.com", ["password"] = "whatever-123456" });
        var (wrong, wrongBody) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "lock@example.com", ["password"] = "wrong-password-1" });
        unknown.StatusCode.Should().Be(wrong.StatusCode);
        unknownBody.Should().Contain("email or password is incorrect");
        wrongBody.Should().Contain("email or password is incorrect");

        for (var i = 0; i < 4; i++)
        {
            await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "lock@example.com", ["password"] = "wrong-password-1" });
        }

        // Locked now: even the correct password is refused.
        var (locked, lockedBody) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "lock@example.com", ["password"] = Password });
        locked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        lockedBody.Should().Contain("Too many failed attempts");
        host.Resolver.Requests.Count.Should().Be(resolvedBefore, "a refused login never reaches the tenant mapping");
    }

    [Fact]
    public async Task Registering_an_existing_address_looks_identical_to_a_new_one()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser, "dup@example.com");
        var sentBefore = host.Email.Confirmations.Count;

        var (again, againBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "dup@example.com" });
        var (fresh, freshBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "new@example.com" });

        again.StatusCode.Should().Be(fresh.StatusCode);
        againBody.Should().Be(freshBody);
        host.Email.Confirmations.Count.Should().Be(sentBefore + 1, "only the genuinely new address is mailed");
    }
    [Fact]
    public async Task Breached_and_short_passwords_are_rejected_when_choosing_one_without_using_up_the_link()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"), "password12345");
        var browser = host.Browser();
        await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "b@example.com" });
        var link = host.Email.Confirmations.Should().ContainSingle().Subject.Link;

        var (breached, breachedBody) = await ConfirmAsync(browser, link, "password12345");
        breached.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        breachedBody.Should().Contain("known data breach");

        var (shortPw, shortBody) = await ConfirmAsync(browser, link, "short");
        shortPw.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        shortBody.Should().Contain("at least 10");

        (await ConfirmAsync(browser, link, Password)).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }
    [Fact]
    public async Task Invite_mode_only_creates_accounts_for_invited_addresses_without_telling_the_difference()
    {
        var cfg = SignupTestHost.Config("Invite", false, ("Signup:AllowedEmails:0", "friend@example.com"));
        await using var host = await SignupTestHost.StartAsync(cfg);
        var browser = host.Browser();

        var (invited, invitedBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "friend@example.com" });
        var (stranger, strangerBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "stranger@example.com" });

        invited.StatusCode.Should().Be(stranger.StatusCode);
        invitedBody.Should().Be(strangerBody);
        host.Email.Confirmations.Should().ContainSingle().Which.To.Should().Be("friend@example.com");
    }
    [Fact]
    public async Task Forgot_and_reset_password_changes_the_password_and_never_reveals_whether_the_address_exists()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var browser = host.Browser();
        await RegisterAndConfirmAsync(host, browser, "reset@example.com");

        var (known, knownBody) = await browser.PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "reset@example.com" });
        var (unknown, unknownBody) = await browser.PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "ghost@example.com" });
        known.StatusCode.Should().Be(unknown.StatusCode);
        knownBody.Should().Be(unknownBody);
        var reset = host.Email.Resets.Should().ContainSingle().Subject;

        var query = System.Web.HttpUtility.ParseQueryString(reset.Link.Query);
        var (page, _) = await browser.GetAsync(reset.Link.PathAndQuery);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        var (changed, changedBody) = await browser.PostFormAsync(reset.Link.PathAndQuery, "/auth/reset-password",
            new() { ["uid"] = query["uid"]!, ["token"] = query["token"]!, ["password"] = "a brand new passphrase" });
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        changedBody.Should().Contain("Password changed");

        var (old, _) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "reset@example.com", ["password"] = Password });
        old.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (fresh, _) = await browser.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "reset@example.com", ["password"] = "a brand new passphrase" });
        fresh.StatusCode.Should().Be(HttpStatusCode.Redirect);

        // A tampered token is refused.
        var (bad, _) = await browser.PostFormAsync(reset.Link.PathAndQuery, "/auth/reset-password",
            new() { ["uid"] = query["uid"]!, ["token"] = query["token"]![..^2] + "xx", ["password"] = "another new passphrase" });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_post_without_an_antiforgery_token_is_refused()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));

        using var http = host.RawClient();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["email"] = "x@example.com", ["password"] = Password });
        using var response = await http.PostAsync("/auth/register", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        host.Email.Confirmations.Should().BeEmpty();
    }

    [Fact]
    public async Task Attacker_registers_the_victims_address_first_and_never_obtains_a_credential()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var attacker = host.Browser();
        var victim = host.Browser();

        // The attacker even sends a password field: the form has no such input, and the server must ignore it.
        await attacker.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com", ["password"] = "attacker chosen secret" });
        (await attacker.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "victim@example.com", ["password"] = "attacker chosen secret" }))
            .Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an unconfirmed account has no usable password");

        // The real owner registers (or just opens the mail the attacker triggered) and chooses their own password.
        await victim.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com" });
        var link = host.Email.Confirmations.Last().Link;
        (await ConfirmAsync(victim, link, Password)).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await attacker.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "victim@example.com", ["password"] = "attacker chosen secret" }))
            .Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "victim@example.com", ["password"] = Password }))
            .Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Victim_registers_first_and_a_later_attacker_attempt_changes_nothing()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var victim = host.Browser();
        var attacker = host.Browser();

        await victim.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com" });
        var victimLink = host.Email.Confirmations[0].Link;

        // The attacker re-registers the same address: that only mails another link to the address owner.
        await attacker.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "victim@example.com", ["password"] = "attacker chosen secret" });
        var laterLink = host.Email.Confirmations[1].Link;
        host.Email.Confirmations.Should().OnlyContain(c => c.To == "victim@example.com");

        (await ConfirmAsync(victim, victimLink, Password)).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);

        // Even holding the newer link, nobody can set another password afterwards.
        var later = System.Web.HttpUtility.ParseQueryString(laterLink.Query);
        var (redeemed, redeemedBody) = await attacker.PostFormAsync("/auth/register", "/auth/confirm-email",
            new() { ["uid"] = later["uid"]!, ["token"] = later["token"]!, ["password"] = "attacker chosen secret" });
        redeemed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        redeemedBody.Should().Contain("invalid, already used, or has expired", "the request got past antiforgery and was refused on its merits");
        (await attacker.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "victim@example.com", ["password"] = "attacker chosen secret" }))
            .Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await host.Browser().PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "victim@example.com", ["password"] = Password }))
            .Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }
    [Fact]
    public async Task A_password_reset_ends_sessions_that_were_signed_in_before_it()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var signedIn = host.Browser();
        await RegisterAndConfirmAsync(host, signedIn, "revoke@example.com");
        await signedIn.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "revoke@example.com", ["password"] = Password, ["returnUrl"] = "/probe" });
        (await signedIn.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The owner resets the password from another browser.
        var other = host.Browser();
        await other.PostFormAsync("/auth/forgot-password", "/auth/forgot-password", new() { ["email"] = "revoke@example.com" });
        var reset = host.Email.Resets.Should().ContainSingle().Subject;
        var query = System.Web.HttpUtility.ParseQueryString(reset.Link.Query);
        await other.PostFormAsync(reset.Link.PathAndQuery, "/auth/reset-password",
            new() { ["uid"] = query["uid"]!, ["token"] = query["token"]!, ["password"] = "a brand new passphrase" });

        // The old session is rejected (the cookie handler turns that into a login redirect), a fresh sign-in works.
        var (after, _) = await signedIn.GetAsync("/probe");
        after.StatusCode.Should().Be(HttpStatusCode.Redirect);
        after.Headers.Location!.OriginalString.Should().Contain("/auth/login");
        var (fresh, _) = await other.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "revoke@example.com", ["password"] = "a brand new passphrase", ["returnUrl"] = "/probe" });
        fresh.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await other.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
    [Fact]
    public async Task Failing_logins_from_elsewhere_lock_new_sign_ins_but_do_not_sign_the_owner_out()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));
        var owner = host.Browser();
        await RegisterAndConfirmAsync(host, owner, "owner@example.com");
        await owner.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "owner@example.com", ["password"] = Password, ["returnUrl"] = "/probe" });

        var attacker = host.Browser();
        for (var i = 0; i < 5; i++)
        {
            await attacker.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "owner@example.com", ["password"] = "guess-number-" + i });
        }

        var (blocked, _) = await attacker.PostFormAsync("/auth/login", "/auth/local/login", new() { ["email"] = "owner@example.com", ["password"] = Password });
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the account is locked for new sign-ins");
        (await owner.GetAsync("/probe")).Response.StatusCode.Should().Be(HttpStatusCode.OK, "an existing session must survive someone else's failed attempts");
    }
    [Fact]
    public async Task Oidc_button_and_route_follow_ShowOnHosts()
    {
        var onLan = SignupTestHost.Config("Open", oidc: true, ("Auth:Oidc:ShowOnHosts:0", "auth.lan"));
        await using var host = await SignupTestHost.StartAsync(onLan);

        var (_, publicPage) = await host.Browser("app.example.com").GetAsync("/auth/login");
        publicPage.Should().NotContain("/auth/oidc");
        var (publicOidc, _) = await host.Browser("app.example.com").GetAsync("/auth/oidc");
        publicOidc.StatusCode.Should().Be(HttpStatusCode.NotFound, "a hidden button alone would not stop a hand-typed URL");

        var (_, lanPage) = await host.Browser("auth.lan").GetAsync("/auth/login");
        lanPage.Should().Contain("/auth/oidc");
    }

    [Fact]
    public async Task Empty_ShowOnHosts_offers_oidc_everywhere_as_today()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open", oidc: true));

        var (_, page) = await host.Browser("anything.example.com").GetAsync("/auth/login");
        page.Should().Contain("/auth/oidc");
    }

    [Fact]
    public async Task Only_configured_providers_are_enabled_and_challenge_the_providers_authorize_endpoint()
    {
        var cfg = SignupTestHost.Config("Open", oidc: false,
            ("Auth:External:Google:ClientId", "g-id"), ("Auth:External:Google:ClientSecret", "g-secret"),
            ("Auth:External:Facebook:ClientId", "only-an-id"),
            ("Auth:External:Apple:ClientId", "com.example.services"), ("Auth:External:Apple:TeamId", "TEAM123456"),
            ("Auth:External:Apple:KeyId", "KEY1234567"), ("Auth:External:Apple:PrivateKey", "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----"),
            ("Auth:External:X:ClientId", "x-id"), ("Auth:External:X:ClientSecret", "x-secret"));
        await using var host = await SignupTestHost.StartAsync(cfg);

        host.Services.GetRequiredService<EnabledExternalProviders>().Providers.Select(p => p.Scheme).Should().Equal("Google", "Apple", "X");

        var browser = host.Browser();
        var (google, _) = await browser.GetAsync("/auth/external/google?returnUrl=%2Fbudget");
        google.StatusCode.Should().Be(HttpStatusCode.Redirect);
        google.Headers.Location!.OriginalString.Should().StartWith("https://accounts.google.com/").And.Contain("client_id=g-id");
        var (x, _) = await browser.GetAsync("/auth/external/x");
        x.Headers.Location!.Host.Should().EndWith("twitter.com");
        var (apple, _) = await browser.GetAsync("/auth/external/apple");
        apple.Headers.Location!.Host.Should().Be("appleid.apple.com");

        (await browser.GetAsync("/auth/external/facebook")).Response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await browser.GetAsync("/auth/external/microsoft")).Response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var (_, loginPage) = await browser.GetAsync("/auth/login");
        loginPage.Should().Contain("/auth/external/Google").And.Contain("/auth/external/Apple").And.NotContain("/auth/external/Facebook");
    }

    private static async Task RegisterAndConfirmAsync(SignupTestHost host, TestBrowser browser, string email)
    {
        await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = email });
        var link = host.Email.Confirmations.Last(c => c.To == email).Link;
        (await ConfirmAsync(browser, link, Password)).Response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    /// <summary>Redeems the emailed link the way the browser does: show the form for the link, then post the chosen password with its antiforgery token.</summary>
    private static Task<(HttpResponseMessage Response, string Body)> ConfirmAsync(TestBrowser browser, Uri link, string password)
    {
        var query = System.Web.HttpUtility.ParseQueryString(link.Query);
        return browser.PostFormAsync(link.PathAndQuery, "/auth/confirm-email", new() { ["uid"] = query["uid"]!, ["token"] = query["token"]!, ["password"] = password });
    }
}
