using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// The operator setup wizard (#297): household-only, secrets never disclosed (bodies, logs, audit), state and applied configuration survive a new host,
/// live Stripe keys need confirmation, and a mode cannot be enabled before its readiness gate is met. Every probe is a fake: nothing here can reach
/// Stripe, Cloudflare or an SMTP server, and no value below is a real key.
/// </summary>
[Collection("ApiIntegration")]
public sealed class SetupEndpointTests(SetupApiFactory factory) : IAsyncLifetime
{
    private const string TestKey = "sk_test_FAKE_not_a_real_key_0001";
    private const string LiveKey = "sk_live_FAKE_not_a_real_key_0002";
    private const string Webhook = "whsec_FAKE_not_real_0003";
    private const string SmtpPassword = "smtp-pass-FAKE-0004";

    public async Task InitializeAsync()
    {
        await factory.ResetAsync();
        factory.ResetFakes();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text.Length == 0 ? "null" : text).RootElement.Clone();
    }

    private static JsonElement Step(JsonElement overview, string id) =>
        overview.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    private static JsonElement Field(JsonElement step, string key) =>
        step.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key);

    private static Task<HttpResponseMessage> Save(HttpClient client, string step, object values) =>
        client.PutAsJsonAsync($"/api/setup/steps/{step}", new { values });

    private static async Task<HttpResponseMessage> SaveAndVerify(HttpClient client, string step, object values)
    {
        (await Save(client, step, values)).StatusCode.Should().Be(HttpStatusCode.OK);
        var verify = await client.PostAsync($"/api/setup/steps/{step}/verify", null);
        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        return verify;
    }

    [Theory]
    [InlineData("GET", "/api/setup")]
    [InlineData("GET", "/api/setup/steps/stripe")]
    [InlineData("PUT", "/api/setup/steps/stripe")]
    [InlineData("POST", "/api/setup/steps/stripe/verify")]
    [InlineData("POST", "/api/setup/steps/mx/live-check")]
    [InlineData("POST", "/api/setup/stripe/live-confirmation")]
    [InlineData("POST", "/api/setup/keys/directory-key/generate")]
    [InlineData("POST", "/api/setup/keys/directory-key/confirm-backup")]
    [InlineData("PUT", "/api/setup/mode")]
    [InlineData("POST", "/api/setup/stripe/provision")]
    [InlineData("POST", "/api/setup/smtp/test-send")]
    [InlineData("POST", "/api/setup/smtp/dns-check")]
    [InlineData("GET", "/api/setup/rehearsals")]

    [InlineData("GET", "/api/setup/hub")]
    [InlineData("POST", "/api/setup/rehearsals/escrow/prove")]
    [InlineData("POST", "/api/setup/rehearsals/duplicates/detect")]
    [InlineData("POST", "/api/setup/rehearsals/duplicates/snapshot")]
    [InlineData("POST", "/api/setup/rehearsals/duplicates/remove")]
    public async Task Another_tenant_is_forbidden_on_every_setup_route(string method, string path)
    {
        var other = factory.CreateAuthenticatedClient(Guid.NewGuid());
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method != "GET")
        {
            request.Content = JsonContent.Create(new { });
        }

        var response = await other.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        factory.Stripe.Calls.Should().Be(0);
    }

    [Fact]
    public async Task The_operator_sees_every_step_and_nothing_is_set_on_a_fresh_install()
    {
        var client = factory.CreateAuthenticatedClient();

        var overview = await Json(await client.GetAsync("/api/setup"));

        var ids = overview.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        ids.Should().Contain(["public-base-url", "keys", "smtp", "turnstile", "social-google", "social-facebook", "social-microsoft", "social-apple", "social-x", "stripe", "quiltt", "simplefin", "mx", "go-live"]);
        overview.GetProperty("canStoreSecrets").GetBoolean().Should().BeTrue();
        Step(overview, "stripe").GetProperty("status").GetString().Should().Be("NotStarted");
        Field(Step(overview, "stripe"), "secret-key").GetProperty("isSet").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_saved_secret_is_never_returned_logged_or_stored_in_the_clear()
    {
        var client = factory.CreateAuthenticatedClient();

        var saved = await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });
        var savedBody = await saved.Content.ReadAsStringAsync();
        var overviewBody = await (await client.GetAsync("/api/setup")).Content.ReadAsStringAsync();
        var stepBody = await (await client.GetAsync("/api/setup/steps/stripe")).Content.ReadAsStringAsync();
        var verifyBody = await (await client.PostAsync("/api/setup/steps/stripe/verify", null)).Content.ReadAsStringAsync();

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var body in new[] { savedBody, overviewBody, stepBody, verifyBody })
        {
            body.Should().NotContain(TestKey).And.NotContain(Webhook);
        }

        var field = Field(Step(JsonDocument.Parse(overviewBody).RootElement, "stripe"), "secret-key");
        field.GetProperty("isSet").GetBoolean().Should().BeTrue();
        field.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        factory.Logs.Lines.Should().NotContain(l => l.Contains(TestKey, StringComparison.Ordinal) || l.Contains(Webhook, StringComparison.Ordinal));

        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT value, is_secret FROM setup_values WHERE config_key = 'Billing:Stripe:SecretKey'", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().StartWith("v2:").And.NotContain(TestKey);
        reader.GetBoolean(1).Should().BeTrue();
    }

    [Fact]
    public async Task Setup_actions_are_audited_without_values()
    {
        var client = factory.CreateAuthenticatedClient();
        await SaveAndVerify(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });

        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT action, coalesce(target, '') FROM audit_events WHERE action LIKE 'setup.%' ORDER BY id", conn);
        var rows = new List<(string Action, string Target)>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        rows.Select(r => r.Action).Should().Contain(["setup.save", "setup.verify"]);
        rows.Should().OnlyContain(r => !r.Target.Contains(TestKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_values_are_refused_without_echoing_them()
    {
        var client = factory.CreateAuthenticatedClient();

        var badKey = await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = "pk_test_FAKE_publishable_0005" });
        var badField = await Save(client, "stripe", new Dictionary<string, string> { ["nope"] = "x" });
        var wrongStep = await Save(client, "does-not-exist", new Dictionary<string, string> { ["x"] = "y" });

        badKey.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badKey.Content.ReadAsStringAsync()).Should().NotContain("pk_test_FAKE_publishable_0005");
        badField.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongStep.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_live_key_is_refused_until_live_mode_is_confirmed_and_never_reaches_Stripe_unconfirmed()
    {
        var client = factory.CreateAuthenticatedClient();

        var refused = await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = LiveKey });
        var wrongPhrase = await client.PostAsJsonAsync("/api/setup/stripe/live-confirmation", new { confirmed = true, phrase = "yes please" });
        var confirmed = await client.PostAsJsonAsync("/api/setup/stripe/live-confirmation", new { confirmed = true, phrase = "USE LIVE KEYS" });
        var accepted = await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = LiveKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });
        await client.PostAsJsonAsync("/api/setup/stripe/live-confirmation", new { confirmed = false, phrase = (string?)null });
        factory.Stripe.PricesAreLive = true;
        var verifyUnconfirmed = await Json(await client.PostAsync("/api/setup/steps/stripe/verify", null));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        wrongPhrase.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        verifyUnconfirmed.GetProperty("ok").GetBoolean().Should().BeFalse();
        verifyUnconfirmed.GetProperty("message").GetString().Should().Contain("live");
        factory.Stripe.Calls.Should().Be(0, "a live key that was not confirmed must not even be sent to Stripe");
    }

    [Fact]
    public async Task A_test_key_verifies_against_the_fake_and_reports_the_mode_and_failures_are_actionable()
    {
        var client = factory.CreateAuthenticatedClient();
        await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });

        var ok = await Json(await client.PostAsync("/api/setup/steps/stripe/verify", null));
        factory.Stripe.FailWith = "Stripe rejected the key (invalid, expired or revoked). Copy a fresh secret key from the Stripe dashboard.";
        var failed = await Json(await client.PostAsync("/api/setup/steps/stripe/verify", null));
        var overview = await Json(await client.GetAsync("/api/setup"));

        ok.GetProperty("ok").GetBoolean().Should().BeTrue();
        ok.GetProperty("step").GetProperty("mode").GetString().Should().Be("test");
        failed.GetProperty("ok").GetBoolean().Should().BeFalse();
        failed.GetProperty("message").GetString().Should().Contain("fresh secret key").And.NotContain(TestKey);
        Step(overview, "stripe").GetProperty("status").GetString().Should().Be("Failed");
        Step(overview, "stripe").GetProperty("message").GetString().Should().Contain("fresh secret key");
    }

    [Fact]
    public async Task Changing_a_value_makes_the_step_unverified_again()
    {
        var client = factory.CreateAuthenticatedClient();
        await SaveAndVerify(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });

        await Save(client, "stripe", new Dictionary<string, string> { ["price-base"] = "price_base_2" });

        var step = Step(await Json(await client.GetAsync("/api/setup")), "stripe");
        step.GetProperty("status").GetString().Should().Be("InProgress");
    }

    [Fact]
    public async Task State_and_applied_configuration_survive_a_new_host_and_the_old_host_reports_a_restart_is_needed()
    {
        var client = factory.CreateAuthenticatedClient();
        await SaveAndVerify(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });
        await SaveAndVerify(client, "smtp", new Dictionary<string, string> { ["host"] = "smtp.example.test", ["from"] = "no-reply@example.test", ["password"] = SmtpPassword });
        var before = await Json(await client.GetAsync("/api/setup"));

        using var restarted = factory.WithWebHostBuilder(_ => { });
        var second = restarted.CreateClient();
        second.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        second.DefaultRequestHeaders.Add("X-Tenant-Id", FlowLedgerApiFactory.DemoTenantId.ToString());
        var after = await Json(await second.GetAsync("/api/setup"));
        var config = restarted.Services.GetRequiredService<IConfiguration>();

        Step(before, "stripe").GetProperty("restartRequired").GetBoolean().Should().BeTrue("the running host read the values before they were saved");
        Step(after, "stripe").GetProperty("status").GetString().Should().Be("Verified");
        Step(after, "stripe").GetProperty("restartRequired").GetBoolean().Should().BeFalse("the new host loaded the saved values at startup");
        Step(after, "smtp").GetProperty("status").GetString().Should().Be("Verified");
        Field(Step(after, "smtp"), "host").GetProperty("value").GetString().Should().Be("smtp.example.test");
        Field(Step(after, "smtp"), "password").GetProperty("isSet").GetBoolean().Should().BeTrue();
        config["Billing:Stripe:SecretKey"].Should().Be(TestKey, "an Apply=Api secret is decrypted into the API host's configuration at startup");
        config["Billing:BasePlan:PriceId"].Should().Be("price_base_1");
        config["Email:Smtp:Host"].Should().BeNullOrEmpty("Apply=Environment values are not fed to the host: the web host cannot read this database");
    }

    [Fact]
    public async Task An_environment_value_wins_and_the_field_is_locked()
    {
        using var withEnvironment = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["Email:Smtp:Host"] = "env.example.test" })));
        var client = withEnvironment.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", FlowLedgerApiFactory.DemoTenantId.ToString());

        var overview = await Json(await client.GetAsync("/api/setup"));
        var attempt = await Save(client, "smtp", new Dictionary<string, string> { ["host"] = "wizard.example.test" });

        var host = Field(Step(overview, "smtp"), "host");
        host.GetProperty("locked").GetBoolean().Should().BeTrue();
        host.GetProperty("source").GetString().Should().Be("environment");
        host.GetProperty("value").GetString().Should().Be("env.example.test");
        attempt.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Foss_hides_payment_setup_and_refuses_direct_changes()
    {
        using var off = factory.WithWebHostBuilder(b => b.UseSetting("SAAS_MODE", "false").UseSetting("FOSS_MODE", "true"));
        using var client = off.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", FlowLedgerApiFactory.DemoTenantId.ToString());

        var overview = await Json(await client.GetAsync("/api/setup"));
        overview.GetProperty("steps").EnumerateArray().Should().NotContain(s => s.GetProperty("id").GetString() == "stripe");
        (await client.GetStringAsync("/api/setup/hub")).Should().NotContainEquivalentOf("stripe").And.NotContainEquivalentOf("billing");
        (await client.GetAsync("/api/setup/steps/stripe")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/setup/stripe/provision", new { dryRun = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync("/api/setup/mode", new { billingMode = "Enabled" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_whole_wizard_answers_404_when_switched_off()
    {
        using var off = factory.WithWebHostBuilder(b => b.UseSetting("Setup:Enabled", "false"));
        var client = off.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", FlowLedgerApiFactory.DemoTenantId.ToString());

        (await client.GetAsync("/api/setup")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_generated_key_is_returned_once_and_only_its_fingerprint_is_kept()
    {
        var client = factory.CreateAuthenticatedClient();

        var generated = await client.PostAsync("/api/setup/keys/directory-key/generate", null);
        var key = await Json(generated);
        var value = key.GetProperty("value").GetString()!;
        var keyId = key.GetProperty("keyId").GetString()!;
        var overviewBody = await (await client.GetAsync("/api/setup")).Content.ReadAsStringAsync();
        var wrongId = await client.PostAsJsonAsync("/api/setup/keys/directory-key/confirm-backup", new { keyId = "ffffffff" });
        var tickBoxOnly = await client.PostAsJsonAsync("/api/setup/keys/directory-key/confirm-backup", new { keyId });
        var confirmed = await client.PostAsJsonAsync("/api/setup/keys/directory-key/confirm-backup", new { keyId, readBack = value });
        var again = await client.PostAsync("/api/setup/keys/directory-key/generate", null);

        generated.Headers.CacheControl!.NoStore.Should().BeTrue();
        Convert.FromBase64String(value).Should().HaveCount(32);
        key.GetProperty("environmentName").GetString().Should().Be("TenantProtection__DirectoryKey");
        overviewBody.Should().NotContain(value);
        overviewBody.Should().Contain(keyId);
        wrongId.StatusCode.Should().Be(HttpStatusCode.Conflict);
        tickBoxOnly.StatusCode.Should().Be(HttpStatusCode.Conflict, "an unrecoverable key needs the escrow read-back, not a tick-box");
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict, "a confirmed key is never replaced from the wizard");
        factory.Logs.Lines.Should().NotContain(l => l.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_that_already_exists_on_the_host_is_not_regenerated()
    {
        var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsync("/api/setup/keys/secrets-key/generate", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Signup_and_billing_cannot_be_enabled_before_their_gates_are_met()
    {
        var client = factory.CreateAuthenticatedClient();

        var invite = await client.PutAsJsonAsync("/api/setup/mode", new { signupMode = "Invite" });
        var billing = await client.PutAsJsonAsync("/api/setup/mode", new { billingMode = "Enabled" });
        var closed = await client.PutAsJsonAsync("/api/setup/mode", new { signupMode = "Closed", billingMode = "Disabled" });

        invite.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await invite.Content.ReadAsStringAsync()).Should().Contain("Public address");
        billing.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await billing.Content.ReadAsStringAsync()).Should().Contain("Stripe");
        closed.StatusCode.Should().Be(HttpStatusCode.OK, "Closed and Disabled are the way back and are always allowed");
    }

    [Fact]
    public async Task Verified_steps_open_the_gates_in_the_documented_order()
    {
        var client = factory.CreateAuthenticatedClient();

        await SaveAndVerify(client, "public-base-url", new Dictionary<string, string> { ["url"] = "https://flow.example.test" });
        (await client.PostAsync("/api/setup/steps/keys/verify", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SaveAndVerify(client, "smtp", new Dictionary<string, string> { ["host"] = "smtp.example.test", ["from"] = "no-reply@example.test" });
        var invite = await client.PutAsJsonAsync("/api/setup/mode", new { signupMode = "Invite" });
        var open = await client.PutAsJsonAsync("/api/setup/mode", new { signupMode = "Open" });
        await SaveAndVerify(client, "turnstile", new Dictionary<string, string> { ["provider"] = "turnstile", ["sitekey"] = "0x4AAAFAKE", ["secret"] = "0x4AAAFAKESECRET" });
        var openAfter = await client.PutAsJsonAsync("/api/setup/mode", new { signupMode = "Open" });
        await SaveAndVerify(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook, ["price-base"] = "price_base_1", ["price-connectivity"] = "price_conn_1", ["price-addons"] = "tax=price_tax_1, business=price_business_1, premium=price_premium_1", ["success-url"] = "https://flow.example.test/ok", ["cancel-url"] = "https://flow.example.test/no", ["portal-return-url"] = "https://flow.example.test/s" });
        var billing = await client.PutAsJsonAsync("/api/setup/mode", new { billingMode = "Enabled" });

        invite.StatusCode.Should().Be(HttpStatusCode.OK, await invite.Content.ReadAsStringAsync());
        open.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await open.Content.ReadAsStringAsync()).Should().Contain("Turnstile");
        openAfter.StatusCode.Should().Be(HttpStatusCode.OK);
        // Everything the wizard can verify is verified and the saved Stripe values make the billing configuration valid; what is left is the directory store,
        // which is host configuration (and which this test host deliberately leaves off).
        billing.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var detail = await billing.Content.ReadAsStringAsync();
        detail.Should().Contain("TenantProtection:Directory").And.NotContain("SecretKey is required").And.NotContain("PriceId").And.NotContain("Stripe");
        factory.Smtp.Hosts.Should().Contain("smtp.example.test");
    }

    [Fact]
    public async Task A_failing_smtp_check_blocks_the_gate_with_actionable_text()
    {
        var client = factory.CreateAuthenticatedClient();
        factory.Smtp.FailWith = "The server refused the login. Check the user name and password.";

        await Save(client, "smtp", new Dictionary<string, string> { ["host"] = "smtp.example.test", ["from"] = "no-reply@example.test", ["username"] = "u", ["password"] = SmtpPassword });
        var verify = await Json(await client.PostAsync("/api/setup/steps/smtp/verify", null));

        verify.GetProperty("ok").GetBoolean().Should().BeFalse();
        verify.GetProperty("message").GetString().Should().Contain("refused the login").And.NotContain(SmtpPassword);
    }

    [Fact]
    public async Task The_rehearsals_hub_lists_four_stages_in_order_with_no_store_and_the_step_is_optional()
    {
        var client = factory.CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/setup/rehearsals");
        var hub = await Json(response);
        var overview = await Json(await client.GetAsync("/api/setup"));

        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        hub.GetProperty("stages").EnumerateArray().Select(s => s.GetProperty("id").GetString()).Should().Equal("escrow", "duplicates", "stripe", "smtp");
        hub.GetProperty("stages").EnumerateArray().Should().OnlyContain(s => s.GetProperty("state").GetString() == "not-run");
        var step = Step(overview, "rehearsal");
        step.GetProperty("optional").GetBoolean().Should().BeTrue();
        step.GetProperty("kind").GetString().Should().Be("Rehearsal");
        step.GetProperty("group").GetString().Should().Be("Go live");
    }

    [Fact]
    public async Task Proving_the_escrow_never_echoes_logs_audits_or_stores_the_pasted_key()
    {
        var client = factory.CreateAuthenticatedClient();
        const string wrong = "WRONG-KEK-FAKE-not-a-real-key-0002";

        var bad = await client.PostAsJsonAsync("/api/setup/rehearsals/escrow/prove", new { kek = wrong });
        var good = await client.PostAsJsonAsync("/api/setup/rehearsals/escrow/prove", new { kek = SetupApiFactory.FakeEscrow.ValidKek });
        var badBody = await bad.Content.ReadAsStringAsync();
        var goodBody = await good.Content.ReadAsStringAsync();

        bad.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(badBody).RootElement.GetProperty("proven").GetBoolean().Should().BeFalse();
        good.Headers.CacheControl!.NoStore.Should().BeTrue();
        JsonDocument.Parse(goodBody).RootElement.GetProperty("proven").GetBoolean().Should().BeTrue();
        foreach (var secret in new[] { wrong, SetupApiFactory.FakeEscrow.ValidKek })
        {
            badBody.Should().NotContain(secret);
            goodBody.Should().NotContain(secret);
            factory.Logs.Lines.Should().NotContain(l => l.Contains(secret, StringComparison.Ordinal));
        }

        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var values = new NpgsqlCommand("SELECT config_key, coalesce(value, ''), is_secret FROM setup_values WHERE config_key LIKE 'setup:flag:rehearsal:%'", conn);
        var rows = new List<(string Key, string Value, bool Secret)>();
        await using (var reader = await values.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        rows.Should().Contain(r => r.Key == "setup:flag:rehearsal:escrow:status" && r.Value == "passed");
        rows.Should().OnlyContain(r => !r.Secret && !r.Value.Contains("FAKE", StringComparison.Ordinal));
        await using var audit = new NpgsqlCommand("SELECT action || ' ' || coalesce(target, '') FROM audit_events WHERE action LIKE 'setup.rehearsal%'", conn);
        var auditRows = new List<string>();
        await using (var reader = await audit.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                auditRows.Add(reader.GetString(0));
            }
        }

        auditRows.Should().HaveCount(2).And.OnlyContain(r => r.StartsWith("setup.rehearsal_escrow ", StringComparison.Ordinal));
        auditRows.Should().NotContain(r => r.Contains("FAKE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_duplicate_tenant_flow_detects_snapshots_and_removes_only_with_the_proof_the_token_and_a_backup()
    {
        var client = factory.CreateAuthenticatedClient();
        var mirror = SetupApiFactory.FakeDuplicates.Mirror;
        var token = "remove-" + mirror.ToString("N")[..12];

        var detect = await Json(await client.PostAsync("/api/setup/rehearsals/duplicates/detect", null));
        detect.GetProperty("expectedMirrorRows").GetInt32().Should().Be(735);
        detect.GetProperty("scope").GetString().Should().Contain("Primary shard only");
        detect.GetProperty("tenants").EnumerateArray().Single(t => t.GetProperty("isHousehold").GetBoolean()).GetProperty("removable").GetBoolean().Should().BeFalse();

        var noProof = await client.PostAsJsonAsync("/api/setup/rehearsals/duplicates/remove", new { tenantId = mirror, confirmation = token });
        noProof.StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await client.PostAsJsonAsync("/api/setup/rehearsals/escrow/prove", new { kek = SetupApiFactory.FakeEscrow.ValidKek })).StatusCode.Should().Be(HttpStatusCode.OK);

        var wrongToken = await client.PostAsJsonAsync("/api/setup/rehearsals/duplicates/remove", new { tenantId = mirror, confirmation = "remove-nope" });
        wrongToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var noBackup = await client.PostAsJsonAsync("/api/setup/rehearsals/duplicates/remove", new { tenantId = mirror, confirmation = token });
        noBackup.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await noBackup.Content.ReadAsStringAsync()).Should().Contain("No verified backup");
        factory.Duplicates.Removed.Should().BeEmpty();

        (await client.PostAsync("/api/setup/rehearsals/duplicates/snapshot", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var removed = await client.PostAsJsonAsync("/api/setup/rehearsals/duplicates/remove", new { tenantId = mirror, confirmation = token });

        removed.StatusCode.Should().Be(HttpStatusCode.OK, await removed.Content.ReadAsStringAsync());
        factory.Duplicates.Removed.Should().Equal(mirror);
        var hub = await Json(await client.GetAsync("/api/setup/rehearsals"));
        hub.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "duplicates").GetProperty("state").GetString().Should().Be("passed");
    }

    [Fact]
    public async Task The_onboarding_hub_lists_every_step_and_rehearsal_in_order_and_names_the_next_action()
    {
        var client = factory.CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/setup/hub");
        var hub = await Json(response);
        var overview = await Json(await client.GetAsync("/api/setup"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var ids = hub.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
        ids.Where(i => !i.StartsWith("rehearsal:", StringComparison.Ordinal)).Should()
            .BeEquivalentTo(overview.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!).Where(i => i != "rehearsal"));
        ids.Where(i => i.StartsWith("rehearsal:", StringComparison.Ordinal)).Should().Equal("rehearsal:escrow", "rehearsal:duplicates", "rehearsal:stripe", "rehearsal:smtp");
        var next = hub.GetProperty("next");
        next.GetProperty("itemId").GetString().Should().Be(overview.GetProperty("nextStepId").GetString());
        next.GetProperty("action").GetProperty("route").GetString().Should().Be("/setup?step=public-base-url");
        hub.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "keys").GetProperty("status").GetString().Should().Be("blocked");
    }

    [Fact]
    public async Task Ready_names_the_open_wizard_steps_for_json_callers_without_a_secret_and_keeps_its_status()
    {
        var client = factory.CreateAuthenticatedClient();
        (await Save(client, "stripe", new Dictionary<string, string> { ["secret-key"] = TestKey, ["webhook-secret"] = Webhook })).StatusCode.Should().Be(HttpStatusCode.OK);
        using var anonymous = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/ready");
        request.Headers.Accept.ParseAdd("application/json");

        var response = await anonymous.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var plain = await anonymous.GetAsync("/ready");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "open steps never turn /ready red");
        plain.StatusCode.Should().Be(HttpStatusCode.OK);
        var root = JsonDocument.Parse(body).RootElement;
        (await plain.Content.ReadAsStringAsync()).Should().Be(root.GetProperty("status").GetString(), "the plain-text body is still just the overall status");
        var check = root.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "setup-wizard");
        check.GetProperty("status").GetString().Should().Be("Healthy");
        check.GetProperty("incompleteCount").GetInt32().Should().BeGreaterThan(0);
        body.Should().NotContain("Public address").And.NotContain("Stripe billing").And.NotContain("Sign-up").And.NotContain("incompleteSteps", "anonymous /ready reports counts only");
        check.GetProperty("optionalIncompleteCount").GetInt32().Should().BeGreaterThan(0);
        body.Should().NotContain(TestKey).And.NotContain(Webhook).And.NotContain("SecretKey");
    }

    [Theory]
    [InlineData("/api/setup/rehearsals/escrow/prove")]
    [InlineData("/api/setup/rehearsals/duplicates/detect")]
    [InlineData("/api/setup/rehearsals/duplicates/snapshot")]
    [InlineData("/api/setup/rehearsals/duplicates/remove")]
    public async Task The_key_and_erasure_rehearsal_routes_sit_behind_the_data_admin_gate(string path)
    {
        const string adminKey = "admin-key-0123456789abcdef0123456789abcdef";
        using var gated = factory.WithWebHostBuilder(b => b.UseSetting("DataAdmin:Key", adminKey));
        var client = gated.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", "Bearer " + FlowLedgerApiFactory.DevApiKey);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", FlowLedgerApiFactory.DemoTenantId.ToString());

        var noToken = await client.PostAsJsonAsync(path, new { kek = "x", tenantId = SetupApiFactory.FakeDuplicates.Mirror, confirmation = "x" });
        using var wrong = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { kek = "x" }) };
        wrong.Headers.Add("X-Admin-Token", "not-the-key");
        var wrongToken = await client.SendAsync(wrong);

        noToken.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrongToken.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        factory.Duplicates.Removed.Should().BeEmpty();
    }
}
