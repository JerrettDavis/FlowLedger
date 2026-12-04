using FlowLedger.Application.Features.Setup;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Application.Tests.Features.Setup;

/// <summary>The wizard's rules with in-memory ports (#297): validation, precedence, live-key confirmation, redaction, gating, key generation. No network, no real keys.</summary>
public sealed class SetupServiceTests
{
    private const string TestKey = "sk_test_FAKE_not_a_real_key_0001";
    private const string LiveKey = "sk_live_FAKE_not_a_real_key_0002";

    private sealed class MemoryStore : ISetupStore
    {
        public Dictionary<string, SetupStoredValue> Values { get; } = [];

        public Dictionary<string, SetupStepState> States { get; } = [];

        public bool CanStoreSecrets { get; set; } = true;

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

    private sealed class FakeHost : ISetupHost
    {
        public Dictionary<string, string> Environment { get; } = [];

        public Dictionary<string, string> Config { get; } = [];

        public DateTimeOffset StartedUtc { get; set; } = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

        public bool Enabled => true;

        public bool IsDevelopment { get; set; }

        public string? EnvironmentValue(string configKey) => Environment.GetValueOrDefault(configKey);

        public string? ConfigValue(string configKey) => Environment.GetValueOrDefault(configKey) ?? Config.GetValueOrDefault(configKey);
    }

    private sealed class FixedVerifier(string id, Func<SetupVerifyContext, SetupVerifyResult> result) : ISetupVerifier
    {
        public int Calls { get; private set; }

        public string Id => id;

        public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(result(context));
        }
    }

    private sealed class NoBillingProblems(params string[] problems) : ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending) => problems;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (SetupService Service, MemoryStore Store, FakeHost Host, Clock Clock) Build(IEnumerable<ISetupVerifier>? verifiers = null, ISetupBillingCheck? billing = null)
    {
        var store = new MemoryStore();
        var host = new FakeHost();
        var clock = new Clock();
        return (new SetupService(store, host, verifiers ?? [], billing ?? new NoBillingProblems(), clock, NullLogger<SetupService>.Instance), store, host, clock);
    }

    private static Dictionary<string, string?> Values(params (string Key, string? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    [Fact]
    public void Every_registry_step_is_well_formed()
    {
        SetupRegistry.Steps.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        foreach (var step in SetupRegistry.Steps)
        {
            step.Requires.All(r => SetupRegistry.Find(r) != null).Should().BeTrue(step.Id);
            step.Fields.Select(f => f.Key).Should().OnlyHaveUniqueItems(step.Id);
            step.Fields.All(f => f.Kind != SetupFieldKind.Choice || f.Choices != null).Should().BeTrue(step.Id);
        }

        SetupRegistry.Steps.SelectMany(s => s.Fields).Select(f => f.ConfigKey).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Social_steps_show_the_exact_redirect_uri_from_the_public_base_url()
    {
        var google = SetupRegistry.Find("social-google")!;

        var shown = google.Displays!(new SetupContext("https://flow.example.test")).Single();

        shown.Value.Should().Be("https://flow.example.test/signin-google");
        SetupRegistry.Find("stripe")!.Displays!(new SetupContext("https://flow.example.test")).Single().Value
            .Should().Be("https://flow.example.test/api/billing/stripe/webhook");
    }

    [Fact]
    public async Task A_secret_is_refused_without_an_encryption_key_and_nothing_is_stored()
    {
        var (service, store, _, _) = Build();
        store.CanStoreSecrets = false;

        var result = await service.SaveAsync("stripe", Values(("secret-key", TestKey)), default);

        result.Status.Should().Be(409);
        result.Detail.Should().Contain("Secrets__EncryptionKey").And.NotContain(TestKey);
        store.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task Null_keeps_the_stored_value_and_an_empty_string_clears_it()
    {
        var (service, store, _, _) = Build();
        await service.SaveAsync("stripe", Values(("price-base", "price_1")), default);

        await service.SaveAsync("stripe", Values(("price-base", null), ("price-connectivity", "price_2")), default);
        var kept = store.Values["Billing:BasePlan:PriceId"].Value;
        await service.SaveAsync("stripe", Values(("price-base", "")), default);

        kept.Should().Be("price_1");
        store.Values.Should().NotContainKey("Billing:BasePlan:PriceId");
        store.Values.Should().ContainKey("Billing:Connectivity:PriceId");
    }

    [Fact]
    public async Task An_environment_value_locks_the_field_and_is_shown_as_the_source()
    {
        var (service, _, host, _) = Build();
        host.Environment["Email:Smtp:Host"] = "env.example.test";

        var save = await service.SaveAsync("smtp", Values(("host", "wizard.example.test")), default);
        var step = (await service.GetStepAsync("smtp", default)).Value!;

        save.Status.Should().Be(409);
        var field = step.Fields.Single(f => f.Key == "host");
        field.Locked.Should().BeTrue();
        field.Source.Should().Be("environment");
        field.Value.Should().Be("env.example.test");
    }

    [Fact]
    public async Task A_secret_field_never_carries_a_value_even_when_the_environment_supplies_it()
    {
        var (service, _, host, _) = Build();
        host.Environment["Email:Smtp:Password"] = "env-smtp-password-FAKE";

        var step = (await service.GetStepAsync("smtp", default)).Value!;

        var field = step.Fields.Single(f => f.Key == "password");
        field.IsSet.Should().BeTrue();
        field.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_verifier_message_that_leaks_a_secret_is_masked()
    {
        var verifier = new FixedVerifier("stripe", c => new SetupVerifyResult(false, $"Stripe said no to {c.Get("secret-key")}."));
        var (service, _, _, _) = Build([verifier]);
        await service.SaveAsync("stripe", Values(("secret-key", TestKey), ("webhook-secret", "whsec_FAKE_1"), ("price-base", "price_1"), ("success-url", "https://a.test/ok"), ("cancel-url", "https://a.test/no"), ("portal-return-url", "https://a.test/s")), default);

        var result = (await service.VerifyAsync("stripe", default)).Value!;

        result.Message.Should().NotContain(TestKey).And.Contain("***");
    }

    [Fact]
    public async Task A_verifier_that_throws_reports_a_generic_failure_without_its_message()
    {
        var verifier = new FixedVerifier("stripe", _ => throw new InvalidOperationException("connection string had password=hunter2"));
        var (service, _, _, _) = Build([verifier]);
        await service.SaveAsync("stripe", Values(("secret-key", TestKey), ("webhook-secret", "whsec_FAKE_1"), ("price-base", "price_1"), ("success-url", "https://a.test/ok"), ("cancel-url", "https://a.test/no"), ("portal-return-url", "https://a.test/s")), default);

        var result = (await service.VerifyAsync("stripe", default)).Value!;

        result.Ok.Should().BeFalse();
        result.Message.Should().NotContain("hunter2");
    }

    [Fact]
    public async Task Missing_required_fields_fail_verification_before_any_verifier_runs()
    {
        var verifier = new FixedVerifier("stripe", _ => new SetupVerifyResult(true, "ok"));
        var (service, _, _, _) = Build([verifier]);

        var result = (await service.VerifyAsync("stripe", default)).Value!;

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("Secret or restricted key");
        verifier.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Live_keys_need_the_exact_phrase_and_confirmation_can_be_withdrawn()
    {
        var (service, store, _, _) = Build();

        var refused = await service.SaveAsync("stripe", Values(("secret-key", LiveKey)), default);
        var badPhrase = await service.SetLiveConfirmationAsync(true, "use live keys", default);
        var confirmed = await service.SetLiveConfirmationAsync(true, SetupService.LiveConfirmationPhrase, default);
        var accepted = await service.SaveAsync("stripe", Values(("secret-key", LiveKey)), default);
        var withdrawn = await service.SetLiveConfirmationAsync(false, null, default);

        refused.Status.Should().Be(409);
        badPhrase.Status.Should().Be(400);
        confirmed.Value!.LiveConfirmed.Should().BeTrue();
        accepted.Ok.Should().BeTrue();
        withdrawn.Value!.LiveConfirmed.Should().BeFalse();
        store.Values.Should().NotContainKey(SetupRegistry.LiveConfirmedFlag);
        accepted.Value!.Mode.Should().Be("live");
    }

    [Fact]
    public async Task Modes_open_up_only_when_their_gate_is_ready_and_billing_config_must_validate()
    {
        var verifiers = SetupRegistry.Steps.Where(s => s.VerifierId is not null)
            .Select(s => s.VerifierId!).Distinct().Select(id => (ISetupVerifier)new FixedVerifier(id, _ => new SetupVerifyResult(true, "ok"))).ToList();
        var (service, store, _, clock) = Build(verifiers, new NoBillingProblems("Billing:Trains is empty"));

        (await service.SetModeAsync("Invite", null, default)).Status.Should().Be(409);
        await service.SaveAsync("public-base-url", Values(("url", "https://flow.example.test")), default);
        await service.VerifyAsync("public-base-url", default);
        await service.VerifyAsync("keys", default);
        await service.SaveAsync("smtp", Values(("host", "smtp.example.test"), ("from", "a@example.test")), default);
        await service.VerifyAsync("smtp", default);
        var invite = await service.SetModeAsync("Invite", null, default);
        await service.SaveAsync("stripe", Values(("secret-key", TestKey), ("webhook-secret", "whsec_FAKE_1"), ("price-base", "price_1"), ("success-url", "https://a.test/ok"), ("cancel-url", "https://a.test/no"), ("portal-return-url", "https://a.test/s")), default);
        await service.VerifyAsync("stripe", default);
        var billing = await service.SetModeAsync(null, "Enabled", default);
        var closed = await service.SetModeAsync("Closed", "Disabled", default);
        var empty = await service.SetModeAsync(null, null, default);

        invite.Ok.Should().BeTrue();
        invite.Value!.EnvironmentLines.Should().Equal("Signup__Mode=Invite");
        billing.Status.Should().Be(409);
        billing.Detail.Should().Contain("Billing:Trains is empty");
        closed.Ok.Should().BeTrue();
        empty.Status.Should().Be(400);
        store.Values["Billing:Mode"].Value.Should().Be("Disabled");
        clock.Now.Should().BeAfter(default);
    }

    [Fact]
    public async Task Generating_a_key_returns_it_once_and_keeps_only_a_fingerprint()
    {
        var (service, store, _, _) = Build();

        var generated = (await service.GenerateKeyAsync("directory-key", default)).Value!;
        var overview = await service.GetOverviewAsync(default);

        Convert.FromBase64String(generated.Value).Should().HaveCount(32);
        generated.KeyId.Should().Be(SetupKeys.KeyId(generated.Value));
        store.Values.Values.Should().NotContain(v => v.Value != null && v.Value.Contains(generated.Value, StringComparison.Ordinal));
        System.Text.Json.JsonSerializer.Serialize(overview).Should().NotContain(generated.Value);
        (await service.GenerateKeyAsync("nope", default)).Status.Should().Be(404);
    }

    [Fact]
    public async Task A_key_already_on_the_host_is_not_regenerated_and_a_signing_key_is_hex()
    {
        var (service, _, host, _) = Build();
        host.Config["TenantProtection:DirectoryKey"] = Convert.ToBase64String(new byte[32]);

        var existing = await service.GenerateKeyAsync("directory-key", default);
        var signing = (await service.GenerateKeyAsync("tenant-signing-key", default)).Value!;

        existing.Status.Should().Be(409);
        signing.Value.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task Confirming_a_kek_or_directory_key_backup_needs_the_key_read_back_from_escrow()
    {
        var (service, _, _, _) = Build();
        var kek = (await service.GenerateKeyAsync("kek", default)).Value!;
        var signing = (await service.GenerateKeyAsync("secrets-key", default)).Value!;

        (await service.ConfirmKeyBackupAsync("kek", kek.KeyId, null, default)).Status.Should().Be(409);
        (await service.ConfirmKeyBackupAsync("kek", kek.KeyId, Convert.ToBase64String(new byte[32]), default)).Status.Should().Be(409);
        (await service.ConfirmKeyBackupAsync("kek", kek.KeyId, " " + kek.Value + " ", default)).Status.Should().Be(200);
        (await service.ConfirmKeyBackupAsync("secrets-key", signing.KeyId, null, default)).Status.Should().Be(200, "recoverable keys keep the plain confirmation");
    }

    [Theory]
    [InlineData("https://flow.example.com", false, true)]
    [InlineData("https://flow.example.com/", false, false)]
    [InlineData("https://flow.example.com/app", false, false)]
    [InlineData("http://flow.example.com", false, false)]
    [InlineData("http://localhost:5000", true, true)]
    [InlineData("flow.example.com", false, false)]
    public void The_public_base_url_must_be_an_https_origin(string value, bool development, bool valid)
    {
        (SetupFieldValidator.PublicBaseUrlError(value, development) is null).Should().Be(valid);
    }

    [Theory]
    [InlineData("sk_test_abcdefghijk", "test")]
    [InlineData("rk_live_abcdefghijk", "live")]
    [InlineData("pk_test_abcdefghijk", null)]
    [InlineData("sk_test_", null)]
    [InlineData("whsec_abcdefghijk", null)]
    public void Stripe_key_mode_is_read_from_the_prefix(string key, string? mode)
    {
        SetupFieldValidator.StripeKeyMode(key).Should().Be(mode);
    }
}
