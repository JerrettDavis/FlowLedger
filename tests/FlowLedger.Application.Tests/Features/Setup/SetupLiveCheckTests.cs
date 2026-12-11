using System.Security.Cryptography;
using System.Text.Json;
using FlowLedger.Application.Features.Setup;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>
/// The live provider checks (#338, #308): social sign-in (discovery, redirect URI, id/secret shape, Apple JWT), Quiltt reachability, and the stored dated
/// result. Fake probes only: nothing here touches a real provider, and every test asserts no credential reaches a message, a check or a stored flag.
/// </summary>
public sealed class SetupLiveCheckTests
{
    private const string Base = "https://flow.example.test";
    private const string GoogleId = "1234567890-abc.apps.googleusercontent.com";
    private const string GoogleSecret = "GOCSPX-SUPER-SECRET-VALUE-0001";

    private sealed class Oidc : IOidcDiscoveryProbe
    {
        public List<string> Urls { get; } = [];

        public OidcMetadata Metadata { get; set; } = new("https://accounts.google.com", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token");

        public string? Fail { get; set; }

        public Task<OidcMetadata> FetchAsync(string discoveryUrl, CancellationToken ct)
        {
            Urls.Add(discoveryUrl);
            if (Fail is not null)
            {
                throw new SetupProbeException(Fail);
            }

            // Apple's own document unless the test set a specific one.
            return Task.FromResult(discoveryUrl.Contains("apple", StringComparison.Ordinal) && Metadata.Issuer == "https://accounts.google.com"
                ? new OidcMetadata("https://appleid.apple.com", "https://appleid.apple.com/auth/authorize", "https://appleid.apple.com/auth/token")
                : Metadata);
        }
    }

    private sealed class Quiltt : IQuilttProbe
    {
        public int Calls { get; private set; }

        public string? Fail { get; set; }

        public Task ProbeAsync(CancellationToken ct)
        {
            Calls++;
            return Fail is null ? Task.CompletedTask : throw new SetupProbeException(Fail);
        }
    }

    private sealed class Host(bool development = false) : ISetupHost
    {
        public Dictionary<string, string> Config { get; } = [];

        public DateTimeOffset StartedUtc => default;

        public bool Enabled => true;

        public bool IsDevelopment => development;

        public string? EnvironmentValue(string configKey) => null;

        public string? ConfigValue(string configKey) => Config.GetValueOrDefault(configKey);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public Dictionary<string, SetupStepState> States { get; } = [];

        public bool CanStoreSecrets => true;

        public Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStepState>>([.. States.Values]);

        public Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SetupStoredValue>>([.. Values.Values]);

        public Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct)
        {
            foreach (var w in writes)
            {
                if (w.Value is null)
                {
                    Values.Remove(w.ConfigKey);
                }
                else
                {
                    Values[w.ConfigKey] = new SetupStoredValue(w.ConfigKey, stepId, w.Value, w.IsSecret, now);
                }
            }

            States[stepId] = new SetupStepState(stepId, SetupStepStatus.InProgress, null, null, now);
            return Task.CompletedTask;
        }

        public Task SetStateAsync(SetupStepState state, CancellationToken ct)
        {
            States[state.StepId] = state;
            return Task.CompletedTask;
        }
    }

    private sealed class NoBilling : ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending) => [];
    }

    private sealed class Echoing(string id, string leak) : ISetupVerifier
    {
        public string Id => id;

        public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct) =>
            Task.FromResult(new SetupVerifyResult(true, $"ok {leak}", Checks: [new SetupCheck("probe", SetupCheck.Pass, $"saw {leak}")]));
    }

    private static SetupVerifyContext Context(string step, string? baseUrl, params (string, string?)[] values) =>
        new(SetupRegistry.Find(step)!, values.ToDictionary(v => v.Item1, v => v.Item2, StringComparer.Ordinal), new Dictionary<string, string?>(), false, baseUrl);

    private static SocialSetupVerifier Social(Oidc? oidc = null, bool development = false, Clock? clock = null) =>
        new(oidc ?? new Oidc(), new Host(development), clock ?? new Clock());

    private static SetupVerifyContext Google(string? baseUrl = Base, string clientId = GoogleId, string? secret = GoogleSecret) =>
        Context("social-google", baseUrl, ("client-id", clientId), ("client-secret", secret));

    private static void NoSecretIn(SetupVerifyResult result, params string[] secrets)
    {
        var everything = result.Message + string.Join('\n', (result.Checks ?? []).Select(c => c.Name + " " + c.Detail));
        foreach (var secret in secrets)
        {
            everything.Should().NotContain(secret);
        }
    }

    private static (string Pem, string Public) NewAppleKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    [Fact]
    public void Every_social_step_shows_the_exact_redirect_uri_and_a_console_link()
    {
        var expected = new Dictionary<string, string>
        {
            ["social-google"] = "/signin-google",
            ["social-facebook"] = "/signin-facebook",
            ["social-microsoft"] = "/signin-microsoft",
            ["social-x"] = "/signin-twitter",
            ["social-apple"] = "/signin-apple",
        };

        foreach (var (id, path) in expected)
        {
            var step = SetupRegistry.Find(id)!;
            step.VerifierId.Should().Be(SetupRegistry.SocialVerifier);
            step.Links.Should().NotBeEmpty(id);
            step.Links.Should().OnlyContain(l => l.Url.StartsWith("https://", StringComparison.Ordinal));
            step.Displays!(new SetupContext(Base)).Single().Value.Should().Be(Base + path, id);
            SetupRegistry.RedirectUri(id, Base + "/").Should().Be(Base + path);
        }
    }

    [Fact]
    public void Live_check_is_offered_for_the_provider_steps_only()
    {
        SetupRegistry.Steps.Where(SetupRegistry.SupportsLiveCheck).Select(s => s.Id).Should().BeEquivalentTo(
            "turnstile", "simplefin", "mx", "quiltt", "social-google", "social-facebook", "social-microsoft", "social-x", "social-apple");
        SetupRegistry.Find("quiltt")!.VerifierId.Should().Be(SetupRegistry.Quiltt);
    }

    [Fact]
    public async Task Google_passes_every_local_check_names_the_redirect_uri_and_says_what_only_google_can_prove()
    {
        var oidc = new Oidc();

        var result = await Social(oidc).VerifyAsync(Google(), default);

        result.Ok.Should().BeTrue(result.Message);
        oidc.Urls.Should().ContainSingle().Which.Should().Be("https://accounts.google.com/.well-known/openid-configuration");
        result.Checks!.Should().Contain(c => c.Name == "Redirect URI" && c.Outcome == SetupCheck.Pass && c.Detail.Contains(Base + "/signin-google", StringComparison.Ordinal));
        result.Checks.Should().Contain(c => c.Outcome == SetupCheck.Note && c.Name.Contains("Only Google", StringComparison.Ordinal) && c.Detail.Contains("registered", StringComparison.Ordinal));
        result.Message.Should().Contain("Only Google can confirm the redirect URI is registered");
        NoSecretIn(result, GoogleSecret, GoogleId);
    }

    [Theory]
    [InlineData("social-google", "client-id.example.com")]
    [InlineData("social-facebook", "my-app-name")]
    [InlineData("social-microsoft", "not-a-guid")]
    [InlineData("social-apple", "justoneword")]
    [InlineData("social-x", "short")]
    public async Task A_client_id_of_the_wrong_shape_fails_without_repeating_it(string step, string clientId)
    {
        var result = await Social().VerifyAsync(Context(step, Base, ("client-id", clientId), ("client-secret", "abcdefghijkl"), ("team-id", "ABCDE12345"), ("key-id", "ABCDE12345"), ("private-key", NewAppleKey().Pem)), default);

        result.Ok.Should().BeFalse();
        result.Checks!.Should().Contain(c => c.Name == "Client id format" && c.Outcome == SetupCheck.Fail);
        NoSecretIn(result, clientId, "abcdefghijkl");
    }

    [Fact]
    public async Task A_valid_facebook_and_microsoft_id_pass_and_skip_discovery_where_there_is_none()
    {
        var oidc = new Oidc { Metadata = new("https://login.microsoftonline.com/{tenantid}/v2.0", "https://a", "https://t") };

        var facebook = await Social(oidc).VerifyAsync(Context("social-facebook", Base, ("client-id", "123456789012345"), ("client-secret", "0123456789abcdef")), default);
        var microsoft = await Social(oidc).VerifyAsync(Context("social-microsoft", Base, ("client-id", Guid.NewGuid().ToString()), ("client-secret", "abcdefghijkl")), default);
        var x = await Social(oidc).VerifyAsync(Context("social-x", Base, ("client-id", "abcdefghij12345"), ("client-secret", "abcdefghijkl")), default);

        facebook.Ok.Should().BeTrue(facebook.Message);
        microsoft.Ok.Should().BeTrue(microsoft.Message);
        x.Ok.Should().BeTrue(x.Message);
        oidc.Urls.Should().ContainSingle().Which.Should().Contain("login.microsoftonline.com");
        facebook.Checks!.Should().Contain(c => c.Name == "Provider metadata" && c.Outcome == SetupCheck.Note);
    }

    [Fact]
    public async Task A_discovery_document_with_the_wrong_issuer_or_no_endpoints_fails()
    {
        var wrongIssuer = await Social(new Oidc { Metadata = new("https://evil.example", "https://a", "https://t") }).VerifyAsync(Google(), default);
        var noEndpoints = await Social(new Oidc { Metadata = new("https://accounts.google.com", null, null) }).VerifyAsync(Google(), default);

        wrongIssuer.Ok.Should().BeFalse();
        wrongIssuer.Checks!.Should().Contain(c => c.Name == "Provider metadata" && c.Outcome == SetupCheck.Fail && c.Detail.Contains("issuer", StringComparison.Ordinal));
        noEndpoints.Ok.Should().BeFalse();
    }

    [Fact]
    public async Task An_unreachable_provider_fails_with_the_probes_actionable_message()
    {
        var result = await Social(new Oidc { Fail = "Could not reach accounts.google.com from this server." }).VerifyAsync(Google(), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("Could not reach accounts.google.com");
        NoSecretIn(result, GoogleSecret);
    }

    [Theory]
    [InlineData("http://flow.example.test")]
    [InlineData("https://localhost:5001")]
    [InlineData("https://10.0.0.5")]
    [InlineData(null)]
    public async Task The_redirect_uri_follows_the_public_base_url_rules(string? baseUrl)
    {
        var result = await Social(development: false).VerifyAsync(Google(baseUrl), default);

        result.Ok.Should().BeFalse();
        result.Checks!.Single(c => c.Name == "Redirect URI").Outcome.Should().Be(SetupCheck.Fail);
    }

    [Fact]
    public async Task In_development_an_http_localhost_redirect_uri_is_accepted_but_apple_still_demands_https_on_a_domain()
    {
        var google = await Social(development: true).VerifyAsync(Google("http://localhost:5000"), default);
        var apple = await Social(development: true).VerifyAsync(
            Context("social-apple", "http://localhost:5000", ("client-id", "com.example.flow"), ("client-secret", "x.y.z")), default);

        google.Checks!.Single(c => c.Name == "Redirect URI").Outcome.Should().Be(SetupCheck.Pass);
        apple.Checks!.Single(c => c.Name == "Redirect URI").Outcome.Should().Be(SetupCheck.Fail);
    }

    [Fact]
    public async Task A_missing_or_blank_client_secret_fails()
    {
        var result = await Social().VerifyAsync(Google(secret: " "), default);

        result.Ok.Should().BeFalse();
        result.Checks!.Should().Contain(c => c.Name == "Client secret format" && c.Outcome == SetupCheck.Fail);
    }

    [Fact]
    public async Task Apple_generates_a_client_secret_from_the_key_and_reads_it_back()
    {
        var (pem, _) = NewAppleKey();
        var clock = new Clock();

        var result = await Social(clock: clock).VerifyAsync(
            Context("social-apple", Base, ("client-id", "com.example.flow"), ("team-id", "ABCDE12345"), ("key-id", "KEYID12345"), ("private-key", pem)), default);

        result.Ok.Should().BeTrue(result.Message);
        result.Checks!.Should().Contain(c => c.Name == "Apple client secret" && c.Outcome == SetupCheck.Pass);
        NoSecretIn(result, "BEGIN PRIVATE KEY", pem.Split('\n')[1]);
    }

    [Fact]
    public void A_generated_apple_secret_is_a_verifiable_es256_jwt_with_the_documented_claims()
    {
        var (pem, publicPem) = NewAppleKey();
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        var jwt = AppleClientSecret.Generate("ABCDE12345", "KEYID12345", "com.example.flow", pem, now, out var error);

        error.Should().BeNull();
        var parts = jwt!.Split('.');
        parts.Should().HaveCount(3);
        using var payload = JsonDocument.Parse(Convert.FromBase64String(Pad(parts[1])));
        payload.RootElement.GetProperty("iss").GetString().Should().Be("ABCDE12345");
        payload.RootElement.GetProperty("sub").GetString().Should().Be("com.example.flow");
        payload.RootElement.GetProperty("aud").GetString().Should().Be("https://appleid.apple.com");
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicPem);
        verifier.VerifyData(System.Text.Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Convert.FromBase64String(Pad(parts[2])), HashAlgorithmName.SHA256).Should().BeTrue();

        static string Pad(string s)
        {
            var b = s.Replace('-', '+').Replace('_', '/');
            return b.PadRight(b.Length + ((4 - (b.Length % 4)) % 4), '=');
        }
    }

    [Fact]
    public async Task An_apple_secret_that_is_supplied_is_parsed_and_must_match_the_services_id_audience_and_expiry()
    {
        var (pem, _) = NewAppleKey();
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var good = AppleClientSecret.Generate("ABCDE12345", "KEYID12345", "com.example.flow", pem, now, out _)!;
        var other = AppleClientSecret.Generate("ABCDE12345", "KEYID12345", "com.other.app", pem, now, out _)!;
        var expiredNow = now.AddDays(1);
        var clock = new Clock { Now = now };

        var ok = await Social(clock: clock).VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("client-secret", good)), default);
        var wrongSub = await Social(clock: clock).VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("client-secret", other)), default);
        var expired = await Social(clock: new Clock { Now = expiredNow }).VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("client-secret", good)), default);
        var garbage = await Social(clock: clock).VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("client-secret", "not.a-jwt.atall")), default);
        var wrongTeam = await Social(clock: clock).VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("client-secret", good), ("team-id", "ZZZZZ99999")), default);

        ok.Ok.Should().BeTrue(ok.Message);
        wrongSub.Ok.Should().BeFalse();
        expired.Ok.Should().BeFalse();
        expired.Message.Should().Contain("expired");
        garbage.Ok.Should().BeFalse();
        wrongTeam.Ok.Should().BeFalse();
        foreach (var r in new[] { ok, wrongSub, expired, garbage, wrongTeam })
        {
            NoSecretIn(r, good, other, "not.a-jwt.atall");
        }
    }

    [Fact]
    public async Task Apple_without_a_secret_or_the_three_values_that_generate_one_fails()
    {
        var result = await Social().VerifyAsync(Context("social-apple", Base, ("client-id", "com.example.flow"), ("team-id", "ABCDE12345")), default);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("client secret (JWT), or the team id, key id and private key");
    }

    [Theory]
    [InlineData("TOOSHORT", "KEYID12345")]
    [InlineData("ABCDE12345", "bad key id")]
    public void Apple_generation_rejects_a_malformed_team_or_key_id(string team, string key)
    {
        AppleClientSecret.Generate(team, key, "com.example.flow", NewAppleKey().Pem, DateTimeOffset.UnixEpoch, out var error).Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task An_unreadable_apple_private_key_fails_without_echoing_any_of_it()
    {
        const string junk = "-----BEGIN PRIVATE KEY-----\nTOP-SECRET-JUNK-LINE\n-----END PRIVATE KEY-----";

        var result = await Social().VerifyAsync(
            Context("social-apple", Base, ("client-id", "com.example.flow"), ("team-id", "ABCDE12345"), ("key-id", "KEYID12345"), ("private-key", junk)), default);

        result.Ok.Should().BeFalse();
        NoSecretIn(result, "TOP-SECRET-JUNK-LINE", "-----BEGIN PRIVATE KEY-----");
    }

    [Fact]
    public async Task Quiltt_passes_when_the_values_look_right_and_the_api_answers_but_says_the_key_cannot_be_proved()
    {
        var probe = new Quiltt();

        var result = await new QuilttSetupVerifier(probe).VerifyAsync(
            Context("quiltt", Base, ("environment", "sandbox"), ("api-key", "QUILTT-SECRET-KEY-0123456789"), ("connector", "con_123"), ("webhook-secret", "whsecretvalue")), default);

        result.Ok.Should().BeTrue(result.Message);
        probe.Calls.Should().Be(1);
        result.Checks!.Should().Contain(c => c.Outcome == SetupCheck.Note && c.Name == "Only Quiltt can prove");
        result.Message.Should().Contain("can only be proved by connecting");
        NoSecretIn(result, "QUILTT-SECRET-KEY-0123456789", "whsecretvalue");
    }

    [Fact]
    public async Task Quiltt_fails_when_unreachable_or_the_values_are_malformed()
    {
        var unreachable = await new QuilttSetupVerifier(new Quiltt { Fail = "Could not reach Quiltt from this server." }).VerifyAsync(
            Context("quiltt", Base, ("environment", "sandbox"), ("api-key", "QUILTT-SECRET-KEY-0123456789"), ("connector", "con_123")), default);
        var malformed = await new QuilttSetupVerifier(new Quiltt()).VerifyAsync(
            Context("quiltt", Base, ("environment", "sandbox"), ("api-key", "short key"), ("connector", "a b")), default);

        unreachable.Ok.Should().BeFalse();
        unreachable.Message.Should().Contain("Could not reach Quiltt");
        malformed.Ok.Should().BeFalse();
        malformed.Checks!.Count(c => c.Outcome == SetupCheck.Fail).Should().Be(2);
        NoSecretIn(malformed, "short key");
        NoSecretIn(unreachable, "QUILTT-SECRET-KEY-0123456789");
    }

    // ── the stored, dated, non-secret result ────────────────────────────────────

    private static (SetupService Service, MemoryStore Store, Clock Clock) Service(params ISetupVerifier[] verifiers)
    {
        var store = new MemoryStore();
        var clock = new Clock();
        var host = new Host();
        host.Config["Signup:PublicBaseUrl"] = Base;
        return (new SetupService(store, host, verifiers, new NoBilling(), clock, NullLogger<SetupService>.Instance), store, clock);
    }

    [Fact]
    public async Task A_live_check_stores_status_date_and_checks_as_flags_and_exposes_them_through_the_step_view_without_any_secret()
    {
        const string apiKey = "MX-API-KEY-SECRET-0001";
        var (service, store, clock) = Service(new Echoing(SetupRegistry.Mx, apiKey));
        await service.SaveAsync("mx", new Dictionary<string, string?> { ["environment"] = "sandbox", ["client-id"] = "client-1", ["api-key"] = apiKey }, default);

        var outcome = await service.LiveCheckAsync("mx", default);

        outcome.Ok.Should().BeTrue();
        outcome.Value!.Ok.Should().BeTrue();
        outcome.Value.Step.Status.Should().Be("Verified");
        var live = outcome.Value.Step.LiveCheck!;
        live.Status.Should().Be("passed");
        live.CheckedUtc.Should().Be(clock.Now);
        live.Checks.Should().ContainSingle();
        store.Values.Keys.Where(SetupRegistry.IsFlag).Should().Contain(
            [SetupRegistry.LiveCheckFlag("mx", "status"), SetupRegistry.LiveCheckFlag("mx", "date"), SetupRegistry.LiveCheckFlag("mx", "detail"), SetupRegistry.LiveCheckFlag("mx", "checks")]);
        store.Values[SetupRegistry.LiveCheckFlag("mx", "status")].Value.Should().Be("passed");
        store.Values.Values.Where(v => SetupRegistry.IsFlag(v.ConfigKey)).Should().OnlyContain(v => !v.IsSecret && !(v.Value ?? string.Empty).Contains(apiKey, StringComparison.Ordinal));
        System.Text.Json.JsonSerializer.Serialize(outcome.Value).Should().NotContain(apiKey);
    }

    [Fact]
    public async Task A_failed_live_check_is_stored_as_failed_and_a_step_that_never_ran_one_says_not_run()
    {
        var failing = new FixedFail(SetupRegistry.SimpleFin);
        var (service, _, _) = Service(failing);
        await service.SaveAsync("simplefin", new Dictionary<string, string?> { ["access-url"] = "https://user:pass@bridge.example.test/simplefin" }, default);

        (await service.GetStepAsync("simplefin", default)).Value!.LiveCheck!.Status.Should().Be("notrun");
        var outcome = await service.LiveCheckAsync("simplefin", default);

        outcome.Value!.Ok.Should().BeFalse();
        outcome.Value.Step.Status.Should().Be("Failed");
        outcome.Value.Step.LiveCheck!.Status.Should().Be("failed");
        (await service.GetStepAsync("smtp", default)).Value!.LiveCheck.Should().BeNull();
    }

    [Fact]
    public async Task Plain_verify_of_a_provider_step_also_keeps_the_dated_result_so_the_hub_never_lags_the_button_pressed()
    {
        var (service, store, _) = Service(new Echoing(SetupRegistry.Mx, "leak-leak-leak"));
        await service.SaveAsync("mx", new Dictionary<string, string?> { ["environment"] = "sandbox", ["client-id"] = "client-1", ["api-key"] = "k-k-k-k-k-k" }, default);

        await service.VerifyAsync("mx", default);

        store.Values.Should().ContainKey(SetupRegistry.LiveCheckFlag("mx", "status"));
    }

    [Fact]
    public async Task A_live_check_with_required_fields_missing_does_not_record_a_result_and_a_non_provider_step_is_refused()
    {
        var (service, store, _) = Service(new Echoing(SetupRegistry.Mx, "x"));

        var missing = await service.LiveCheckAsync("mx", default);
        var refused = await service.LiveCheckAsync("smtp", default);
        var unknown = await service.LiveCheckAsync("nope", default);

        missing.Value!.Ok.Should().BeFalse();
        store.Values.Keys.Should().NotContain(SetupRegistry.LiveCheckFlag("mx", "status"));
        refused.Status.Should().Be(400);
        unknown.Status.Should().Be(404);
    }

    [Fact]
    public async Task A_verifier_that_throws_records_no_result_and_leaks_nothing()
    {
        var (service, store, _) = Service(new Throwing(SetupRegistry.Mx));
        await service.SaveAsync("mx", new Dictionary<string, string?> { ["environment"] = "sandbox", ["client-id"] = "client-1", ["api-key"] = "THROWN-SECRET-KEY" }, default);

        var outcome = await service.LiveCheckAsync("mx", default);

        outcome.Value!.Ok.Should().BeFalse();
        outcome.Value.Message.Should().NotContain("THROWN-SECRET-KEY");
        store.Values.Keys.Should().NotContain(SetupRegistry.LiveCheckFlag("mx", "status"));
    }

    private sealed class FixedFail(string id) : ISetupVerifier
    {
        public string Id => id;

        public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct) =>
            Task.FromResult(new SetupVerifyResult(false, "SimpleFIN Bridge rejected the access URL."));
    }

    private sealed class Throwing(string id) : ISetupVerifier
    {
        public string Id => id;

        public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct) =>
            throw new InvalidOperationException("boom THROWN-SECRET-KEY");
    }
}
