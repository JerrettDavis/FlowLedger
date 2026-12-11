using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// The live provider checks on the setup wizard (#338, #308): household-only, fake probes only (nothing here can reach SimpleFIN, MX, Quiltt, Google or
/// Cloudflare), the dated result is kept as non-secret flags and shown through the step view, and no secret reaches a body or a log line.
/// </summary>
[Collection("ApiIntegration")]
public sealed class SetupLiveCheckEndpointTests(SetupApiFactory factory) : IAsyncLifetime
{
    private const string MxKey = "MX-API-KEY-FAKE-not-real-0001";
    private const string GoogleSecret = "GOCSPX-FAKE-not-real-secret-0002";
    private const string AccessUrl = "https://user123:pass456@bridge.example.test/simplefin";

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

    private static async Task<HttpResponseMessage> Save(HttpClient client, string step, object values)
    {
        var response = await client.PutAsJsonAsync($"/api/setup/steps/{step}", new { values });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return response;
    }

    [Fact]
    public async Task Another_tenant_is_forbidden_and_no_probe_runs()
    {
        var other = factory.CreateAuthenticatedClient(Guid.NewGuid());

        var response = await other.PostAsync("/api/setup/steps/mx/live-check", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        factory.Live.MxCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_step_without_a_live_check_is_refused_and_an_unknown_step_is_not_found()
    {
        var client = factory.CreateAuthenticatedClient();

        (await client.PostAsync("/api/setup/steps/smtp/live-check", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/api/setup/steps/nope/live-check", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Mx_live_check_runs_the_probe_keeps_a_dated_result_and_never_discloses_the_key()
    {
        var client = factory.CreateAuthenticatedClient();
        (await Save(client, "mx", new Dictionary<string, string> { ["environment"] = "sandbox", ["client-id"] = "client-fake-1", ["api-key"] = MxKey })).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync("/api/setup/steps/mx/live-check", null);
        var body = await response.Content.ReadAsStringAsync();
        var outcome = JsonDocument.Parse(body).RootElement;
        var overview = await (await client.GetAsync("/api/setup")).Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        outcome.GetProperty("ok").GetBoolean().Should().BeTrue();
        factory.Live.MxCalls.Should().Be(1);
        var live = outcome.GetProperty("step").GetProperty("liveCheck");
        live.GetProperty("status").GetString().Should().Be("passed");
        live.GetProperty("checkedUtc").GetDateTimeOffset().Year.Should().BeGreaterThan(2000);
        foreach (var text in new[] { body, overview })
        {
            text.Should().NotContain(MxKey);
        }

        JsonDocument.Parse(overview).RootElement.GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "mx").GetProperty("liveCheck").GetProperty("status").GetString().Should().Be("passed");
        factory.Logs.Lines.Should().NotContain(l => l.Contains(MxKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failing_provider_is_stored_as_failed_with_the_probes_actionable_message()
    {
        var client = factory.CreateAuthenticatedClient();
        await Save(client, "mx", new Dictionary<string, string> { ["environment"] = "sandbox", ["client-id"] = "client-fake-1", ["api-key"] = MxKey });
        factory.Live.FailMx = "MX rejected the client id and API key for sandbox.";

        var outcome = await Json(await client.PostAsync("/api/setup/steps/mx/live-check", null));

        outcome.GetProperty("ok").GetBoolean().Should().BeFalse();
        outcome.GetProperty("message").GetString().Should().Contain("rejected");
        outcome.GetProperty("step").GetProperty("liveCheck").GetProperty("status").GetString().Should().Be("failed");
        outcome.GetProperty("step").GetProperty("status").GetString().Should().Be("Failed");
    }

    [Fact]
    public async Task Simplefin_and_quiltt_live_checks_use_their_probes_and_keep_the_url_out_of_every_body()
    {
        var client = factory.CreateAuthenticatedClient();
        await Save(client, "simplefin", new Dictionary<string, string> { ["access-url"] = AccessUrl });
        await Save(client, "quiltt", new Dictionary<string, string> { ["environment"] = "sandbox", ["api-key"] = "QUILTT-FAKE-KEY-0123456789", ["connector"] = "con_fake" });

        var simplefin = await (await client.PostAsync("/api/setup/steps/simplefin/live-check", null)).Content.ReadAsStringAsync();
        var quiltt = await (await client.PostAsync("/api/setup/steps/quiltt/live-check", null)).Content.ReadAsStringAsync();

        factory.Live.SimpleFinCalls.Should().Be(1);
        factory.Live.QuilttCalls.Should().Be(1);
        simplefin.Should().NotContain("pass456").And.NotContain("user123");
        quiltt.Should().NotContain("QUILTT-FAKE-KEY-0123456789");
        JsonDocument.Parse(quiltt).RootElement.GetProperty("checks").EnumerateArray()
            .Should().Contain(c => c.GetProperty("outcome").GetString() == "note" && c.GetProperty("name").GetString() == "Only Quiltt can prove");
    }

    [Fact]
    public async Task Google_live_check_reads_discovery_validates_the_redirect_uri_and_says_what_only_google_can_prove()
    {
        var client = factory.CreateAuthenticatedClient();
        await Save(client, "public-base-url", new Dictionary<string, string> { ["url"] = "https://flow.example.test" });
        await Save(client, "social-google", new Dictionary<string, string> { ["client-id"] = "1234567890-abc.apps.googleusercontent.com", ["client-secret"] = GoogleSecret });

        var response = await client.PostAsync("/api/setup/steps/social-google/live-check", null);
        var body = await response.Content.ReadAsStringAsync();
        var outcome = JsonDocument.Parse(body).RootElement;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        outcome.GetProperty("ok").GetBoolean().Should().BeTrue(outcome.GetProperty("message").GetString());
        factory.Live.DiscoveryUrls.Should().ContainSingle().Which.Should().Contain("accounts.google.com");
        var checks = outcome.GetProperty("checks").EnumerateArray().ToList();
        checks.Should().Contain(c => c.GetProperty("name").GetString() == "Redirect URI" && c.GetProperty("detail").GetString()!.Contains("https://flow.example.test/signin-google", StringComparison.Ordinal));
        checks.Should().Contain(c => c.GetProperty("outcome").GetString() == "note" && c.GetProperty("detail").GetString()!.Contains("registered", StringComparison.Ordinal));
        body.Should().NotContain(GoogleSecret);
        factory.Logs.Lines.Should().NotContain(l => l.Contains(GoogleSecret, StringComparison.Ordinal));

        var again = await Json(await client.GetAsync("/api/setup/steps/social-google"));
        again.GetProperty("liveCheck").GetProperty("checks").GetArrayLength().Should().BeGreaterThan(3);
        JsonSerializer.Serialize(again).Should().NotContain(GoogleSecret);
    }

    [Fact]
    public async Task A_live_check_without_the_required_values_asks_for_them_and_calls_no_provider()
    {
        var client = factory.CreateAuthenticatedClient();

        var outcome = await Json(await client.PostAsync("/api/setup/steps/mx/live-check", null));

        outcome.GetProperty("ok").GetBoolean().Should().BeFalse();
        outcome.GetProperty("message").GetString().Should().Contain("required fields");
        factory.Live.MxCalls.Should().Be(0);
        outcome.GetProperty("step").GetProperty("liveCheck").GetProperty("status").GetString().Should().Be("notrun");
    }
}
