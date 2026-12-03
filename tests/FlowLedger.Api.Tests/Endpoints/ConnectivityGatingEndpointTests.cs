using System.Net;
using System.Text.Json;
using FlowLedger.Integrations.Simulated;
using FluentAssertions;
using Npgsql;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// ADR 0024 B3 on the real host: with billing gating on and the connectivity subscription inactive, manual sync is skipped as a status,
/// the status/connectors API says why, webhooks are acknowledged but not run, linking a bank returns a structured 402, and not one request
/// reaches the provider. With gating off (the default host) everything behaves as before.
/// </summary>
[Collection("ApiIntegration")]
public sealed class ConnectivityGatingEndpointTests(ConnectivityGateApiFactory gated, FlowLedgerApiFactory open, PausedWebhookApiFactory webhooks) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await gated.ResetAsync();
        await open.ResetAsync();
        await webhooks.ResetAsync();
        gated.Gate.Allowed = true;
        webhooks.Gate.Allowed = true;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task A_manual_sync_while_paused_is_a_200_status_not_an_error_and_calls_no_provider()
    {
        gated.Gate.Allowed = false;
        var before = gated.QuilttRequests;

        var response = await gated.CreateAuthenticatedClient().PostAsync("/api/sync", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonOf(response);
        body.GetProperty("paused").GetBoolean().Should().BeTrue();
        body.GetProperty("pausedReason").GetString().Should().Be("paused: connectivity subscription inactive");
        body.GetProperty("transactionsAdded").GetInt32().Should().Be(0);
        gated.QuilttRequests.Should().Be(before, "a paused tenant makes no provider call");
    }

    [Fact]
    public async Task Sync_status_and_the_connectors_page_report_the_pause_and_its_reason_and_lift_it_on_resubscribe()
    {
        var client = gated.CreateAuthenticatedClient();

        gated.Gate.Allowed = false;
        var paused = await JsonOf(await client.GetAsync("/api/sync/status"));
        paused.GetProperty("paused").GetBoolean().Should().BeTrue();
        paused.GetProperty("pausedReason").GetString().Should().Be("paused: connectivity subscription inactive");
        var connectors = await JsonOf(await client.GetAsync("/api/integrations/connectors"));
        connectors.GetProperty("syncPaused").GetBoolean().Should().BeTrue();
        connectors.GetProperty("syncPausedReason").GetString().Should().Be("paused: connectivity subscription inactive");
        var byId = connectors.GetProperty("connectors").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetString()!);
        byId["Quiltt"].GetProperty("syncPaused").GetBoolean().Should().BeTrue();
        byId["Simulated"].GetProperty("syncPaused").GetBoolean().Should().BeFalse("the free demo connector has nothing to pause");

        gated.Gate.Allowed = true;
        var resumed = await JsonOf(await client.GetAsync("/api/sync/status"));
        resumed.GetProperty("paused").GetBoolean().Should().BeFalse();
        resumed.GetProperty("pausedReason").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Existing_data_stays_readable_while_paused()
    {
        var client = gated.CreateAuthenticatedClient();
        gated.Gate.Allowed = false;

        (await client.GetAsync("/api/accounts")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/transactions")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Linking_a_bank_without_a_subscription_is_a_structured_402_with_the_checkout_route_and_calls_no_provider()
    {
        gated.Gate.Allowed = false;
        var before = gated.QuilttRequests;

        var response = await gated.CreateAuthenticatedClient().PostAsync("/api/integrations/quiltt/session", null);

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var body = await JsonOf(response);
        body.GetProperty("code").GetString().Should().Be("subscription_required");
        body.GetProperty("checkoutRoute").GetString().Should().Be("/api/billing/checkout");
        body.GetProperty("reason").GetString().Should().Be("paused: connectivity subscription inactive");
        gated.QuilttRequests.Should().Be(before);
    }

    [Fact]
    public async Task Linking_a_bank_with_an_active_subscription_reaches_the_provider()
    {
        var before = gated.QuilttRequests;

        var response = await gated.CreateAuthenticatedClient().PostAsync("/api/integrations/quiltt/session", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        gated.QuilttRequests.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task A_webhook_for_a_paused_tenant_is_acknowledged_with_a_2xx_but_not_run()
    {
        var tenant = Guid.NewGuid();
        await SeedConnectionAsync(tenant, "member-paused");
        webhooks.Gate.Allowed = false;

        using var anon = webhooks.CreateClient();
        var (body, sig) = SimulatedFinancialDataProvider.BuildSyntheticWebhookEvent(FlowLedgerApiFactory.WebhookSecret, "SYNC_COMPLETE", "member-paused");
        anon.DefaultRequestHeaders.Add("X-MX-Signature", sig);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var response = await anon.PostAsync("/api/integrations/mx/webhooks", content);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadAsStringAsync()).Should().Contain("paused: connectivity subscription inactive")
            .And.NotContain("received", "the sync job was never enqueued");
        (await AccountsAsync(webhooks, tenant)).Should().Be(0);
    }

    [Fact]
    public async Task With_billing_gating_off_sync_status_is_not_paused_and_sync_runs_as_before()
    {
        var client = open.CreateAuthenticatedClient();

        var status = await JsonOf(await client.GetAsync("/api/sync/status"));
        status.GetProperty("paused").GetBoolean().Should().BeFalse();
        status.GetProperty("pausedReason").ValueKind.Should().Be(JsonValueKind.Null);

        await client.PostAsync("/api/connect", null);
        var sync = await client.PostAsync("/api/sync", null);
        sync.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(sync)).GetProperty("paused").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task With_billing_gating_off_linking_is_never_answered_with_402()
    {
        var response = await open.CreateAuthenticatedClient().PostAsync("/api/integrations/quiltt/session", null);

        response.StatusCode.Should().NotBe(HttpStatusCode.PaymentRequired);
    }

    private async Task SeedConnectionAsync(Guid tenant, string memberId)
    {
        await using var conn = new NpgsqlConnection(webhooks.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO provider_connections (id, tenant_id, provider_name, member_provider_id, institution, status, created_at, updated_at, issue_retryable, issue_requires_user_action, issue_informational, consecutive_failures) " +
            "VALUES (@id, @t, 'Simulated', @m, 'Sim', 'Connected', now(), now(), false, false, false, 0)", conn);
        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("t", tenant);
        cmd.Parameters.AddWithValue("m", memberId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> AccountsAsync(FlowLedgerApiFactory factory, Guid tenant)
    {
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM accounts WHERE tenant_id = @t", conn);
        cmd.Parameters.AddWithValue("t", tenant);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
