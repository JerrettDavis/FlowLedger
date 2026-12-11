using FlowLedger.Application.Features.Setup;
using FlowLedger.Application.Features.Users;
using FluentAssertions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>The read-only checks (#297) against fake probes. Nothing here can reach Stripe, Cloudflare or an SMTP server.</summary>
public sealed class SetupVerifierTests
{
    private sealed class Stripe : IStripeReadClient
    {
        public int Calls { get; private set; }

        public StripePriceInfo? Price { get; set; } = new("price_1", true, false, true);

        public string? Fail { get; set; }

        public Task<string> GetAccountIdAsync(string secretKey, CancellationToken ct)
        {
            Calls++;
            return Fail is null ? Task.FromResult("acct_1") : throw new SetupProbeException(Fail);
        }

        public Task<StripePriceInfo?> GetPriceAsync(string secretKey, string priceId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Price);
        }
    }

    private sealed class Smtp : ISmtpProbe
    {
        public SmtpProbeRequest? Last { get; private set; }

        public string? Fail { get; set; }

        public Task ProbeAsync(SmtpProbeRequest request, CancellationToken ct)
        {
            Last = request;
            return Fail is null ? Task.CompletedTask : throw new SetupProbeException(Fail);
        }
    }

    private sealed class Host : ISetupHost
    {
        public Dictionary<string, string> Config { get; } = [];

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => Config.GetValueOrDefault(configKey);
    }

    private sealed class Db(bool superuser = false) : IDatabaseProbe
    {
        public Task<DatabaseRoleInfo> InspectAsync(CancellationToken ct) => Task.FromResult(new DatabaseRoleInfo("app", superuser, false));
    }

    private static SetupVerifyContext Context(string step, bool live = false, IReadOnlyDictionary<string, string?>? flags = null, params (string, string?)[] values) =>
        new(SetupRegistry.Find(step)!, values.ToDictionary(v => v.Item1, v => v.Item2, StringComparer.Ordinal), flags ?? new Dictionary<string, string?>(), live, "https://flow.example.test");

    private static (string, string?)[] StripeValues(string key = "sk_test_FAKE_0001", string prices = "") =>
        [("secret-key", key), ("webhook-secret", "whsec_FAKE"), ("price-base", "price_1"), ("price-addons", prices)];

    [Fact]
    public async Task Stripe_checks_the_account_and_every_price_and_reports_the_mode()
    {
        var stripe = new Stripe();

        var result = await new StripeSetupVerifier(stripe).VerifyAsync(Context("stripe", values: StripeValues(prices: "ai=price_1")), default);

        result.Ok.Should().BeTrue();
        result.Mode.Should().Be("test");
        stripe.Calls.Should().Be(3, "the account, the base price and one add-on price");
    }

    [Fact]
    public async Task Stripe_refuses_a_live_key_without_confirmation_before_calling_Stripe()
    {
        var stripe = new Stripe();

        var result = await new StripeSetupVerifier(stripe).VerifyAsync(Context("stripe", values: StripeValues("sk_live_FAKE_0001")), default);

        result.Ok.Should().BeFalse();
        result.Mode.Should().Be("live");
        stripe.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, true, "archived")]
    [InlineData(true, true, true, "live mode")]
    [InlineData(true, false, false, "one-time")]
    public async Task Stripe_rejects_archived_wrong_mode_and_one_time_prices(bool active, bool live, bool recurring, string expected)
    {
        var stripe = new Stripe { Price = new StripePriceInfo("price_1", active, live, recurring) };

        var result = await new StripeSetupVerifier(stripe).VerifyAsync(Context("stripe", values: StripeValues()), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain(expected);
    }

    [Fact]
    public async Task Stripe_reports_a_missing_price_and_a_rejected_key_with_actionable_text()
    {
        var missing = await new StripeSetupVerifier(new Stripe { Price = null }).VerifyAsync(Context("stripe", values: StripeValues()), default);
        var rejected = await new StripeSetupVerifier(new Stripe { Fail = "Stripe rejected the key." }).VerifyAsync(Context("stripe", values: StripeValues()), default);

        missing.Message.Should().Contain("price_1").And.Contain("not found");
        rejected.Message.Should().Be("Stripe rejected the key.");
    }

    [Fact]
    public async Task Smtp_passes_the_settings_to_the_probe_and_refuses_clear_text_credentials()
    {
        var probe = new Smtp();
        var verifier = new SmtpSetupVerifier(probe);

        var ok = await verifier.VerifyAsync(Context("smtp", values: [("host", "smtp.example.test"), ("port", "465"), ("starttls", "false"), ("username", "u"), ("password", "p")]), default);
        var clear = await verifier.VerifyAsync(Context("smtp", values: [("host", "smtp.example.test"), ("port", "25"), ("starttls", "false"), ("username", "u"), ("password", "p")]), default);
        var noPassword = await verifier.VerifyAsync(Context("smtp", values: [("host", "smtp.example.test"), ("username", "u")]), default);

        ok.Ok.Should().BeTrue();
        probe.Last!.Port.Should().Be(465);
        clear.Ok.Should().BeFalse();
        noPassword.Ok.Should().BeFalse();
    }

    [Fact]
    public async Task Smtp_failure_text_comes_from_the_probe()
    {
        var result = await new SmtpSetupVerifier(new Smtp { Fail = "The server refused the login." }).VerifyAsync(Context("smtp", values: [("host", "smtp.example.test")]), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Be("The server refused the login.");
    }

    [Fact]
    public async Task Keys_report_what_is_missing_malformed_or_not_the_generated_one()
    {
        var host = new Host();
        var verifier = new KeysSetupVerifier(host, new Db());
        var empty = await verifier.VerifyAsync(Context("keys"), default);

        host.Config["Secrets:EncryptionKey"] = Convert.ToBase64String(new byte[32]);
        host.Config["Api:TenantSigningKey"] = new string('b', 64);
        host.Config["Api:Key"] = "api-key";
        var good = await verifier.VerifyAsync(Context("keys"), default);

        host.Config["TenantProtection:DirectoryKey"] = Convert.ToBase64String(new byte[32]);
        var needsDb = await verifier.VerifyAsync(Context("keys"), default);
        host.Config["ConnectionStrings:directory"] = "Host=db;Database=flowledger;Username=a";
        host.Config["ConnectionStrings:flowledger"] = "Host=db;Port=5432;Database=flowledger;Username=b";
        var sameDb = await verifier.VerifyAsync(Context("keys"), default);
        host.Config["ConnectionStrings:directory"] = "Host=db;Database=flowledger_directory;Username=a";
        var flags = new Dictionary<string, string?> { [SetupRegistry.KeyIdFlag("directory-key")] = "deadbeef" };
        var mismatch = await verifier.VerifyAsync(Context("keys", flags: flags), default);
        flags[SetupRegistry.KeyIdFlag("directory-key")] = SetupKeys.KeyId(host.Config["TenantProtection:DirectoryKey"]);
        var unconfirmed = await verifier.VerifyAsync(Context("keys", flags: flags), default);
        flags[SetupRegistry.KeyBackupFlag("directory-key")] = "true";
        var confirmed = await verifier.VerifyAsync(Context("keys", flags: flags), default);

        empty.Ok.Should().BeFalse();
        empty.Message.Should().Contain("Secrets__EncryptionKey").And.Contain("Api__TenantSigningKey");
        good.Ok.Should().BeTrue();
        needsDb.Message.Should().Contain("ConnectionStrings:directory");
        sameDb.Message.Should().Contain("ledger database");
        mismatch.Message.Should().Contain("not the one generated");
        unconfirmed.Message.Should().Contain("backed up");
        confirmed.Ok.Should().BeTrue();
    }

    [Theory]
    [InlineData("Host=db;Database=a", "host=DB;database=A;Username=x", true)]
    [InlineData("Host=db;Database=a", "Host=db;Database=b", false)]
    [InlineData("Host=db;Port=5433;Database=a", "Host=db;Database=a", false)]
    [InlineData(null, "Host=db;Database=a", false)]
    public void Two_connection_strings_are_the_same_database_when_host_port_and_name_match(string? a, string? b, bool same)
    {
        KeysSetupVerifier.SameDatabase(a, b).Should().Be(same);
    }

    [Fact]
    public async Task Apple_needs_a_secret_or_the_three_values_that_generate_one()
    {
        // Since the live check (#338) the values are inspected, not just counted: placeholder values now fail on their own merits
        // (see SetupLiveCheckTests for the passing paths), but a missing secret is still named as the problem.
        var verifier = new SocialSetupVerifier(new NoDiscovery(), new NoHost(), TimeProvider.System);

        var none = await verifier.VerifyAsync(Context("social-apple", values: [("client-id", "com.example.flow")]), default);
        var placeholders = await verifier.VerifyAsync(Context("social-apple", values: [("client-id", "id"), ("team-id", "t"), ("key-id", "k"), ("private-key", "pem")]), default);

        none.Ok.Should().BeFalse();
        none.Message.Should().Contain("client secret (JWT), or the team id, key id and private key");
        placeholders.Ok.Should().BeFalse();
    }

    private sealed class NoDiscovery : IOidcDiscoveryProbe
    {
        public Task<OidcMetadata> FetchAsync(string discoveryUrl, CancellationToken ct) => throw new SetupProbeException("offline");
    }

    private sealed class NoHost : ISetupHost
    {
        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => false;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => null;
    }

    [Fact]
    public async Task The_rollout_step_shows_what_the_rollout_command_recorded()
    {
        var verifier = new RolloutSetupVerifier();
        Task<SetupVerifyResult> With(string? status) => verifier.VerifyAsync(
            Context("rollout", flags: status is null ? [] : new Dictionary<string, string?> { [SetupRegistry.RolloutStatusFlag] = status, [SetupRegistry.RolloutDetailFlag] = "detail-text" }), default);

        (await With(null)).Ok.Should().BeFalse();
        (await With("planned")).Ok.Should().BeFalse();
        (await With("blocked")).Message.Should().Contain("detail-text");
        (await With("failed")).Ok.Should().BeFalse();
        var ok = await With("ok");
        ok.Ok.Should().BeTrue();
        ok.Message.Should().Contain("detail-text");
        SetupRegistry.Find(SetupRegistry.Rollout)!.Optional.Should().BeTrue("the rollout status must never gate the wizard");
    }

    [Fact]
    public async Task Roles_verifier_reports_the_flag_and_never_gates()
    {
        var off = await new RolesSetupVerifier(new TenantRolesOptions(false)).VerifyAsync(Context("roles"), default);
        var missing = await new RolesSetupVerifier().VerifyAsync(Context("roles"), default);
        var on = await new RolesSetupVerifier(new TenantRolesOptions(true)).VerifyAsync(Context("roles"), default);

        off.Ok.Should().BeFalse();
        missing.Ok.Should().BeFalse();
        on.Ok.Should().BeTrue();
        SetupRegistry.Find(SetupRegistry.Roles)!.Optional.Should().BeTrue("roles status must never gate the wizard");
    }
}
