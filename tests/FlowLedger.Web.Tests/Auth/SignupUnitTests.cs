using System.Net;
using System.Security.Claims;
using FlowLedger.Identity;
using FlowLedger.ServiceDefaults;
using FlowLedger.Web.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Web.Tests.Auth;

public sealed class SignupUnitTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "FlowLedger.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class ListLogger : ILogger<LoggingAccountEmailSender>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private static IConfiguration Cfg(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value)).Build();

    // ── Have I Been Pwned k-anonymity ───────────────────────────────────────────

    [Fact]
    public async Task Hibp_sends_only_the_five_character_prefix_and_matches_the_suffix_locally()
    {
        var (prefix, suffix) = HibpBreachedPasswordChecker.HashParts("password");
        prefix.Should().Be("5BAA6", "the well-known SHA-1 of 'password' is 5BAA61E4C9B93F3F0682250B6CF8331B7EE68FD8");
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"0018A45C4D1DEF81644B54AB7F969B88D65:0\r\n{suffix}:3861493\r\n011053FD0102E94D6AE2F8B83D76FAF94F6:1\r\n"),
        });
        var checker = new HibpBreachedPasswordChecker(new HttpClient(handler) { BaseAddress = new Uri("https://hibp.test/") }, new Microsoft.Extensions.Logging.Abstractions.NullLogger<HibpBreachedPasswordChecker>());

        (await checker.IsBreachedAsync("password")).Should().BeTrue();

        handler.Requests.Should().ContainSingle().Which.AbsolutePath.Should().Be("/range/5BAA6");
        handler.Requests[0].ToString().Should().NotContain(suffix, "the rest of the hash never leaves the server");
    }

    [Fact]
    public async Task Hibp_padding_entries_with_a_zero_count_are_not_a_breach()
    {
        var (_, suffix) = HibpBreachedPasswordChecker.HashParts("a-unique-passphrase-9")
            ;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{suffix}:0\r\n") });
        var checker = new HibpBreachedPasswordChecker(new HttpClient(handler) { BaseAddress = new Uri("https://hibp.test/") }, new Microsoft.Extensions.Logging.Abstractions.NullLogger<HibpBreachedPasswordChecker>());

        (await checker.IsBreachedAsync("a-unique-passphrase-9")).Should().BeFalse();
    }

    [Fact]
    public async Task Hibp_outage_fails_open_so_sign_up_keeps_working()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var checker = new HibpBreachedPasswordChecker(new HttpClient(handler) { BaseAddress = new Uri("https://hibp.test/") }, new Microsoft.Extensions.Logging.Abstractions.NullLogger<HibpBreachedPasswordChecker>());

        (await checker.IsBreachedAsync("anything at all")).Should().BeFalse();
    }

    // ── Social login normalisation ──────────────────────────────────────────────

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void Google_login_is_verified_only_when_the_claim_says_so()
    {
        var verified = ExternalProviders.Normalize(ExternalProviders.Google,
            Principal((ClaimTypes.NameIdentifier, "1234"), (ClaimTypes.Email, "a@gmail.com"), ("email_verified", "True"), (ClaimTypes.Name, "A")));
        verified.Should().Be(new ExternalLogin("google", "1234", "a@gmail.com", true, "A"));

        ExternalProviders.Normalize(ExternalProviders.Google, Principal((ClaimTypes.NameIdentifier, "1234"), (ClaimTypes.Email, "a@gmail.com")))!
            .EmailVerified.Should().BeFalse();
    }

    [Theory]
    [InlineData("Facebook")]
    [InlineData("Microsoft")]
    [InlineData("X")]
    public void Providers_that_do_not_verify_email_never_produce_a_verified_email_even_if_a_claim_says_so(string scheme)
    {
        var provider = ExternalProviders.All.Single(p => p.Scheme == scheme);

        var login = ExternalProviders.Normalize(provider,
            Principal((ClaimTypes.NameIdentifier, "u1"), (ClaimTypes.Email, "victim@example.com"), ("email_verified", "true")))!;

        login.EmailVerified.Should().BeFalse("an unverified social email must never auto-link or admit an invitee");
        login.Issuer.Should().Be(provider.Issuer);
    }

    [Fact]
    public void A_login_without_a_stable_subject_is_refused() =>
        ExternalProviders.Normalize(ExternalProviders.Google, Principal((ClaimTypes.Email, "a@gmail.com"))).Should().BeNull();

    [Fact]
    public void Providers_are_enabled_by_ClientId_plus_ClientSecret_and_Apple_may_generate_its_secret()
    {
        var cfg = Cfg(
            ("Auth:External:Google:ClientId", "id"), ("Auth:External:Google:ClientSecret", "s"),
            ("Auth:External:Facebook:ClientId", "id"),
            ("Auth:External:Microsoft:ClientSecret", "s"),
            ("Auth:External:Apple:ClientId", "svc"), ("Auth:External:Apple:TeamId", "T"), ("Auth:External:Apple:KeyId", "K"), ("Auth:External:Apple:PrivateKey", "pem"));

        ExternalProviders.Enabled(cfg).Select(p => p.Scheme).Should().Equal("Google", "Apple");
    }

    [Fact]
    public async Task A_social_ticket_is_resolved_through_the_shared_mapping_and_stamped_like_an_oidc_session()
    {
        var resolver = new FakeUserResolver();
        var services = new ServiceCollection()
            .AddSingleton<IUserResolver>(resolver)
            .AddSingleton(Options.Create(new SignupOptions { Mode = PublicSignupMode.Invite, AllowedEmails = ["invited@gmail.com"] }))
            .BuildServiceProvider();
        var principal = Principal((ClaimTypes.NameIdentifier, "g-1"), (ClaimTypes.Email, "invited@gmail.com"), ("email_verified", "true"), (ClaimTypes.Name, "Gina"));
        var ctx = Ticket(services, principal);

        await SignupSetup.OnExternalTicketAsync(ctx, ExternalProviders.Google);

        var request = resolver.Requests.Should().ContainSingle().Subject;
        request.Should().Be(new ResolveRequest("google", "g-1", "invited@gmail.com", true, "Gina", AllowProvisioning: true));
        principal.FindFirst("fl_tenant").Should().NotBeNull();
        principal.FindFirst("fl_login_source")!.Value.Should().Be("Google");
        principal.FindFirst("name")!.Value.Should().Be("Gina");
        ctx.Properties!.Items.Should().ContainKey("fl_mapping_checked");
    }

    [Fact]
    public async Task In_invite_mode_a_social_login_that_is_not_invited_is_not_allowed_to_provision()
    {
        var resolver = new FakeUserResolver();
        var services = new ServiceCollection()
            .AddSingleton<IUserResolver>(resolver)
            .AddSingleton(Options.Create(new SignupOptions { Mode = PublicSignupMode.Invite, AllowedEmails = ["invited@gmail.com"] }))
            .BuildServiceProvider();

        // Right address, but Facebook does not verify it: it must not count as invited.
        await SignupSetup.OnExternalTicketAsync(
            Ticket(services, Principal((ClaimTypes.NameIdentifier, "f-1"), (ClaimTypes.Email, "invited@gmail.com"))), ExternalProviders.Facebook);

        resolver.Requests.Single().AllowProvisioning.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_social_login_ends_at_the_failure_page_without_a_session()
    {
        var resolver = new FakeUserResolver { Closed = true };
        var services = new ServiceCollection().AddSingleton<IUserResolver>(resolver)
            .AddSingleton(Options.Create(new SignupOptions { Mode = PublicSignupMode.Open })).BuildServiceProvider();
        var principal = Principal((ClaimTypes.NameIdentifier, "g-2"));
        var ctx = Ticket(services, principal);

        await SignupSetup.OnExternalTicketAsync(ctx, ExternalProviders.Google);

        ctx.Result.Handled.Should().BeTrue();
        ctx.Response.Headers.Location.ToString().Should().Be("/auth/failed");
        principal.FindFirst("fl_tenant").Should().BeNull();
    }

    private static TicketReceivedContext Ticket(IServiceProvider services, ClaimsPrincipal principal)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        var scheme = new AuthenticationScheme("Google", "Google", typeof(GoogleHandler));
        var ticket = new AuthenticationTicket(principal, new AuthenticationProperties(), "Google");
        return new TicketReceivedContext(http, scheme, new GoogleOptions(), ticket) { Principal = principal, Properties = ticket.Properties };
    }

    // ── Settings ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, PublicSignupMode.Closed)]
    [InlineData("", PublicSignupMode.Closed)]
    [InlineData("closed", PublicSignupMode.Closed)]
    [InlineData("Invite", PublicSignupMode.Invite)]
    [InlineData(" open ", PublicSignupMode.Open)]
    public void Signup_mode_defaults_to_closed(string? raw, PublicSignupMode expected) =>
        PublicSignup.Resolve(Cfg(("Signup:Mode", raw))).Should().Be(expected);

    [Fact]
    public void Signup_mode_does_not_change_when_the_oidc_signup_mode_is_set()
    {
        // Auth:SignUp:Mode (OIDC tenant creation, default InviteOnly) is a different key and must not turn FlowLedger sign-up on.
        PublicSignup.Resolve(Cfg(("Auth:SignUp:Mode", "Open"))).Should().Be(PublicSignupMode.Closed);
        MultiUserSettings.SignInEnabled(Cfg(("Auth:SignUp:Mode", "Open"))).Should().BeFalse();
    }

    [Fact]
    public void Signing_in_is_enabled_by_oidc_or_by_signup_and_nothing_changes_when_signup_is_closed()
    {
        MultiUserSettings.SignInEnabled(Cfg()).Should().BeFalse();
        MultiUserSettings.SignInEnabled(Cfg(("Auth:Oidc:Authority", "https://idp/"), ("Auth:Oidc:ClientId", "x"))).Should().BeTrue();
        MultiUserSettings.SignInEnabled(Cfg(("Signup:Mode", "Open"))).Should().BeTrue();
    }

    [Fact]
    public void Signup_without_oidc_outside_development_still_requires_a_signed_tenant_assertion()
    {
        var act = () => MultiUserSettings.ValidateSigning(Cfg(("Signup:Mode", "Open")), new Env("Production"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Api:TenantSigningKey*");
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("Invite")]
    public void Trusting_unverified_email_is_refused_when_signup_is_on_even_without_oidc(string mode)
    {
        var cfg = Cfg(("Signup:Mode", mode), ("Tenancy:TrustUnverifiedEmail", "true"));

        var act = () => MultiUserSettings.Validate(cfg, new Env("Development"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage("*TrustUnverifiedEmail*");
    }

    [Fact]
    public void Trusting_unverified_email_is_untouched_when_signup_is_closed()
    {
        var cfg = Cfg(("Tenancy:TrustUnverifiedEmail", "true"));

        MultiUserSettings.Validate(cfg, new Env("Development"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }
    [Theory]
    [InlineData(new string[0], "anything.example.com", true)]
    [InlineData(new[] { "auth.lan" }, "auth.lan", true)]
    [InlineData(new[] { "auth.lan" }, "AUTH.LAN", true)]
    [InlineData(new[] { "auth.lan" }, "app.example.com", false)]
    [InlineData(new[] { "auth.lan" }, null, false)]
    [InlineData(new[] { "", " " }, "app.example.com", true)]
    public void The_oidc_button_shows_on_ShowOnHosts_and_everywhere_when_empty(string[] hosts, string? host, bool expected) =>
        new OidcOptions { Authority = "https://idp/", ClientId = "x", ShowOnHosts = hosts }.ShowsOidcOn(host).Should().Be(expected);

    [Fact]
    public void Without_a_configured_oidc_provider_it_is_never_offered() =>
        new OidcOptions().ShowsOidcOn("auth.lan").Should().BeFalse();

    [Theory]
    [InlineData(PublicSignupMode.Open, "x@y.com", false, true)]
    [InlineData(PublicSignupMode.Invite, "friend@y.com", true, true)]
    [InlineData(PublicSignupMode.Invite, "friend@y.com", false, false)]
    [InlineData(PublicSignupMode.Invite, "stranger@y.com", true, false)]
    [InlineData(PublicSignupMode.Invite, "anyone@family.org", true, true)]
    [InlineData(PublicSignupMode.Invite, "anyone@evil.family.org", true, false)]
    [InlineData(PublicSignupMode.Closed, "friend@y.com", true, false)]
    public void New_tenants_follow_the_signup_mode_and_the_invite_list(PublicSignupMode mode, string email, bool verified, bool expected) =>
        new SignupOptions { Mode = mode, AllowedEmails = ["friend@y.com", " "], AllowedEmailDomains = ["@family.org"] }
            .AllowsNewTenant(email, verified).Should().Be(expected);

    // ── Email sender and startup guards ─────────────────────────────────────────

    [Fact]
    public async Task The_logging_email_sender_never_writes_the_link_outside_development()
    {
        var link = new Uri("https://app.example.com/auth/confirm-email?uid=1&token=SECRET-TOKEN");
        var prod = new ListLogger();
        var dev = new ListLogger();

        await new LoggingAccountEmailSender(prod, new Env("Production")).SendConfirmationAsync(Guid.NewGuid(), "a@b.com", link);
        await new LoggingAccountEmailSender(prod, new Env("Production")).SendPasswordResetAsync(Guid.NewGuid(), "a@b.com", link);
        await new LoggingAccountEmailSender(dev, new Env("Development")).SendConfirmationAsync(Guid.NewGuid(), "a@b.com", link);

        prod.Messages.Should().NotBeEmpty().And.OnlyContain(m => !m.Contains("SECRET-TOKEN", StringComparison.Ordinal) && !m.Contains("a@b.com", StringComparison.Ordinal));
        dev.Messages.Should().ContainSingle().Which.Should().Contain("SECRET-TOKEN");
    }

    [Fact]
    public async Task Startup_refuses_the_logging_sender_outside_development_and_allows_it_in_development()
    {
        var logging = new LoggingAccountEmailSender(new ListLogger(), new Env("Production"));
        var prod = new IdentityStartupGuard(logging, new Env("Production"));
        var dev = new IdentityStartupGuard(logging, new Env("Development"));
        var real = new IdentityStartupGuard(new CapturingEmailSender(), new Env("Production"));

        await FluentActions.Awaiting(() => prod.StartAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*IAccountEmailSender*");
        await dev.StartAsync(CancellationToken.None);
        await real.StartAsync(CancellationToken.None);
    }

    [Fact]
    public void Signup_outside_development_requires_a_public_base_url_and_a_separate_identity_connection()
    {
        var noBase = () => new ServiceCollection().AddFlowLedgerIdentity(
            Cfg(("Signup:Mode", "Open"), ("ConnectionStrings:identity", "Host=a;Database=id")), new Env("Production"));
        noBase.Should().Throw<InvalidOperationException>().WithMessage("*PublicBaseUrl*");

        var noConnection = () => new ServiceCollection().AddFlowLedgerIdentity(
            Cfg(("Signup:Mode", "Open"), ("Signup:PublicBaseUrl", "https://app.example.com")), new Env("Production"));
        noConnection.Should().Throw<InvalidOperationException>().WithMessage("*ConnectionStrings:identity*");

        var sameAsLedger = () => new ServiceCollection().AddFlowLedgerIdentity(
            Cfg(("Signup:Mode", "Open"), ("Signup:PublicBaseUrl", "https://app.example.com"),
                ("ConnectionStrings:identity", "Host=a;Database=flowledger"), ("ConnectionStrings:flowledger", "Host=a;Database=flowledger")),
            new Env("Production"));
        sameAsLedger.Should().Throw<InvalidOperationException>().WithMessage("*identical*");
    }
}
