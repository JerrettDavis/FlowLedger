using System.Net;
using System.Text.Json;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.InvoiceNinja;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Tests.InvoiceNinja;

[Collection("Integration")]
public sealed class InvoiceNinjaConnectionTests(IntegrationTestFixture fixture)
{
    private const string Token = "inv-TOKEN-a1b2c3d4e5f6";

    private static PluginSetup Setup(string baseUrl = InvoiceNinjaRig.Official, string token = Token) => new(baseUrl, token);

    private static string Provider(TestTenantContext tenant) => $"InvoiceNinja-{tenant.UserId:N}";

    /// <summary>The token sealed in the tenant's own row (empty for a disconnect's token-free tombstone), opened with the rig's key.</summary>
    private async Task<string> StoredTokenAsync(InvoiceNinjaRig rig, TestTenantContext tenant)
    {
        await using var db = fixture.CreateDbContext(tenant);
        var row = await db.ProviderConnections.SingleAsync(r => r.ProviderName == Provider(tenant));
        var sealedState = await db.ProviderConnections.Where(r => r.Id == row.Id).Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        var ring = DependencyInjection.SecretsKeyRing(rig.Config, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");
        var json = FlowLedger.Infrastructure.DataSafety.SecretBox.Open(sealedState, ring, FlowLedger.Infrastructure.DataSafety.SecretBox.Aad(tenant.TenantId, InvoiceNinjaPlugin.Definition.SecretPurpose, row.Id));
        return JsonDocument.Parse(json!).RootElement.GetProperty("Token").GetString()!;
    }

    [DockerFact]
    public async Task Configure_stores_sealed_secret_and_status_never_contains_token()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);

        await rig.Connection(db, tenant).ConfigureAsync(Setup(" HTTPS://Invoicing.CO/ ", Token), default);

        await using var read = fixture.CreateDbContext(tenant);
        var row = await read.ProviderConnections.SingleAsync();
        row.ProviderName.Should().Be(Provider(tenant));
        row.MemberProviderId.Should().Be("https://invoicing.co", "host revocation matches on the normalised origin");
        row.Status.Should().Be("Connected");
        var sealedState = await read.ProviderConnections.Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        sealedState.Should().NotBeNullOrEmpty().And.NotContain(Token).And.NotContain("Example Co");

        var status = await rig.Connection(read, tenant).StatusAsync(default);
        status.Should().Be(new PluginStatus("invoice-ninja", true, true, "Example Co", "https://invoicing.co", "Connected", null));
        JsonSerializer.Serialize(status).Should().NotContain(Token);
        status.ToString().Should().NotContain(Token);
        rig.Server.Requests.Should().ContainSingle();
    }

    [DockerFact]
    public async Task Configure_rejects_unapproved_host_in_saas()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);

        var act = () => rig.Connection(db, tenant).ConfigureAsync(Setup("https://unlisted.example.com"), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        rig.Server.Requests.Should().BeEmpty();
        (await fixture.CreateDbContext(tenant).ProviderConnections.CountAsync()).Should().Be(0);

        // An address the base URL rules refuse outright (private, plain http) is a baseUrl error too, before the gate.
        var local = () => rig.Connection(db, tenant).ConfigureAsync(Setup("http://192.168.1.20"), default);
        (await local.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        rig.Server.Requests.Should().BeEmpty();
    }

    [DockerFact]
    public async Task Pending_host_is_saved_without_sending_the_token_and_connects_once_approved()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Pending;
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);

        await rig.Connection(db, tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);

        rig.Server.Requests.Should().BeEmpty("the token is never sent to a host the operator has not approved");
        var pending = await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default);
        pending.State.Should().Be("HostPending");
        pending.Connected.Should().BeFalse();
        pending.Host.Should().Be(InvoiceNinjaRig.Approved);
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeFalse();
        rig.Server.Requests.Should().BeEmpty();

        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Should().Be(new PluginTestResult(true, "Example Co", null));
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("Connected");
    }

    public static TheoryData<string> BadTokens => new()
    {
        "",
        "   ",
        "abc def",
        "abc\tdef",
        "abc\ndef",
        "abc\u0001def",
        "abc def",
        new string('a', 513),
    };

    [DockerTheory]
    [MemberData(nameof(BadTokens))]
    public async Task Configure_rejects_token_with_whitespace_empty_or_513_chars(string token)
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);

        var act = () => rig.Connection(db, tenant).ConfigureAsync(Setup(token: token), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("token");
        rig.Server.Requests.Should().BeEmpty();
    }

    [DockerFact]
    public async Task Token_is_trimmed_and_512_chars_is_accepted()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        var token = new string('k', 512);
        await using var db = fixture.CreateDbContext(tenant);

        await rig.Connection(db, tenant).ConfigureAsync(Setup(token: $"  {token}\n"), default);

        rig.Server.Requests.Should().ContainSingle().Which.Headers.GetValues("X-API-TOKEN").Should().Equal(token);
    }

    [DockerFact]
    public async Task Token_is_not_in_logs_or_exceptions()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        var errors = new List<Exception>();
        var results = new List<string>();

        async Task Capture(Func<Task> act)
        {
            try
            {
                await act();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default));
        results.Add(JsonSerializer.Serialize(await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)));
        results.Add(JsonSerializer.Serialize(await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)));
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
        {
            rig.Server.Respond = _ => InvoiceNinjaRig.Json(status, InvoiceNinjaRig.Fixture("ping-401.json"));
            await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default));
            results.Add(JsonSerializer.Serialize(await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)));
        }

        rig.Server.Respond = _ => throw new HttpRequestException($"connection reset");
        await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default));
        await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(token: Token + " x"), default));
        await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup("https://unlisted.example.com"), default));
        await Capture(() => rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default));
        results.Add(JsonSerializer.Serialize(await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)));

        errors.Should().HaveCountGreaterThanOrEqualTo(6);
        errors.Select(e => e.ToString()).Should().OnlyContain(e => !e.Contains(Token));
        results.Should().OnlyContain(r => !r.Contains(Token));
        rig.Logs.Lines.Should().NotBeEmpty("the HTTP client logs every request down to Trace").And.OnlyContain(l => !l.Contains(Token));
        rig.Ledger.Calls.Select(c => c.ToString()).Should().OnlyContain(c => !c.Contains(Token));
    }

    [DockerFact]
    public async Task Disabled_option_blocks_everything()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig(enabled: false);
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);
        var connection = rig.Connection(db, tenant);

        var status = await connection.StatusAsync(default);

        status.Enabled.Should().BeFalse();
        status.State.Should().Be("Disabled");
        await ((Func<Task>)(() => connection.ConfigureAsync(Setup(), default))).Should().ThrowAsync<NotFoundException>();
        await ((Func<Task>)(() => connection.TestAsync(default))).Should().ThrowAsync<NotFoundException>();
        await ((Func<Task>)(() => connection.DisconnectAsync(default))).Should().ThrowAsync<NotFoundException>();
        rig.Server.Requests.Should().BeEmpty();
        (await db.ProviderConnections.CountAsync()).Should().Be(0);
    }

    [DockerFact]
    public async Task Without_an_encryption_key_nothing_is_stored()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig(encryption: false);
        var tenant = TestTenantContext.New();
        await using var db = fixture.CreateDbContext(tenant);

        (await rig.Connection(db, tenant).StatusAsync(default)).State.Should().Be("Disabled");
        var act = () => rig.Connection(db, tenant).ConfigureAsync(Setup(), default);

        await act.Should().ThrowAsync<NotFoundException>();
        rig.Server.Requests.Should().BeEmpty();
    }

    [DockerFact]
    public async Task Revoked_host_blocks_requests_without_calling_http()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        rig.Server.Requests.Should().ContainSingle();

        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
        var marked = await new EfPluginHostRevocation(() => [fixture.CreateDbContext(null)], rig.Clock)
            .MarkRevokedAsync(InvoiceNinjaPlugin.Definition, InvoiceNinjaRig.Approved, default);

        marked.Should().Be(1, "the row carries the provider prefix and the normalised origin the revocation looks for");
        var test = await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default);
        test.Ok.Should().BeFalse();
        test.Error.Should().Contain("revoked");
        rig.Server.Requests.Should().ContainSingle("the gate runs before every request");
        var status = await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default);
        status.State.Should().Be("NeedsAttention");
        status.Message.Should().Contain("no longer connect");

        // Reconnecting to an approved server clears the issue.
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        var fixedRow = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        fixedRow.Status.Should().Be("Connected");
        fixedRow.IssueKind.Should().BeNull();
        fixedRow.MemberProviderId.Should().Be(InvoiceNinjaRig.Official);
    }

    [DockerFact]
    public async Task Host_revoked_during_the_first_ping_is_not_saved_connected()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        rig.Server.Respond = _ =>
        {
            // The revocation lands while the authenticated ping is in flight; its scan finds no row yet.
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };
        var tenant = TestTenantContext.New();

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Contain("revoked");
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NeedsAttention", "the connection raises the same issue the revocation would have");
        row.IssueProviderCode.Should().Be(EfPluginHostRevocation.ProviderCode);
        row.IssueRequiresUserAction.Should().BeTrue("the connection-attention alert follows the persisted issue");
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).Connected.Should().BeFalse();
    }

    [DockerFact]
    public async Task A_failed_recheck_after_a_revoked_ping_never_leaves_a_connected_row()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var pinged = false;
        rig.Server.Respond = _ =>
        {
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;   // the operator revokes while the ping is in flight
            pinged = true;
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };
        // The approval check after the ping fails (request aborted, directory unreachable): nothing it did not confirm may be committed.
        rig.Store.BeforeFind = () => pinged ? throw new OperationCanceledException("request aborted") : Task.CompletedTask;
        var tenant = TestTenantContext.New();

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await fixture.CreateDbContext(tenant).ProviderConnections.Where(r => r.Status == "Connected").CountAsync())
            .Should().Be(0, "a Connected row committed before the operator's decision is re-read could escape the revocation alert");
    }

    [DockerFact]
    public async Task A_disconnect_during_a_test_ping_is_not_undone()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        rig.Server.Respond = _ =>
        {
            // The user disconnects (token removed) while the test's authenticated ping is in flight.
            rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };

        var test = await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default);

        test.Ok.Should().BeFalse();
        test.Error.Should().Contain("changed");
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NotConnected", "a test that raced a disconnect must not resurrect the deleted token");
        (await StoredTokenAsync(rig, tenant)).Should().BeEmpty("the disconnect's token-free tombstone stays");
    }

    [DockerFact]
    public async Task A_rejected_token_never_replaces_a_revocation_made_during_the_test_ping()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        var revocation = new EfPluginHostRevocation(() => [fixture.CreateDbContext(null)], rig.Clock);
        rig.Server.Respond = _ =>
        {
            // The operator revokes the host (and marks the row) while the test ping is in flight; the server then refuses the token.
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
            revocation.MarkRevokedAsync(InvoiceNinjaPlugin.Definition, InvoiceNinjaRig.Approved, default).GetAwaiter().GetResult().Should().Be(1);
            return InvoiceNinjaRig.Json(HttpStatusCode.Forbidden, InvoiceNinjaRig.Fixture("ping-401.json"));
        };

        var test = await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default);

        test.Ok.Should().BeFalse();
        test.Error.Should().Contain("revoked", "the operator's decision is what the user has to act on");
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NeedsAttention");
        row.IssueProviderCode.Should().Be(EfPluginHostRevocation.ProviderCode, "token_rejected must not replace host_not_approved");
    }

    [DockerFact]
    public async Task A_disconnect_during_the_first_setup_ping_is_not_undone()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        rig.Server.Respond = _ =>
        {
            // There is no row yet: the disconnect still has to leave a mark the in-flight setup can see.
            rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Be(InvoiceNinjaConnection.ChangedMessage);
        (await fixture.CreateDbContext(tenant).ProviderConnections.Where(r => r.Status == "Connected").CountAsync()).Should().Be(0);
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("NotConnected");
    }

    [DockerFact]
    public async Task A_second_disconnect_during_a_setup_on_a_disconnected_row_is_not_undone()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default);
        rig.Server.Respond = _ =>
        {
            rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(token: Token + "2"), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Be(InvoiceNinjaConnection.ChangedMessage);
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).Status.Should().Be("NotConnected");
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("NotConnected");
    }

    [DockerFact]
    public async Task A_disconnect_during_a_reconnect_ping_is_not_undone()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        rig.Server.Respond = _ =>
        {
            rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(token: Token + "2"), default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Contain("changed");
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NotConnected");
        (await StoredTokenAsync(rig, tenant)).Should().BeEmpty("the disconnect's token-free tombstone stays");
    }

    [DockerFact]
    public async Task A_disconnect_during_a_rejected_test_ping_is_not_undone()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        rig.Server.Respond = _ =>
        {
            rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.Forbidden, InvoiceNinjaRig.Fixture("ping-401.json"));
        };

        // The rejected-token mark writes the row read before the ping; the concurrency check on the sealed state refuses it atomically.
        var test = await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default);

        test.Should().Be(new PluginTestResult(false, null, InvoiceNinjaConnection.ChangedMessage));
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NotConnected");
        row.IssueKind.Should().BeNull();
    }

    [DockerFact]
    public async Task A_disconnect_clears_a_revocation_marked_after_it_read_the_row()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);

        // The disconnect reads the row (no issue), then the operator's revocation marks it, then the disconnect writes.
        await using var disconnecting = fixture.CreateDbContext(tenant);
        _ = await disconnecting.ProviderConnections.SingleAsync();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
        (await new EfPluginHostRevocation(() => [fixture.CreateDbContext(null)], rig.Clock)
            .MarkRevokedAsync(InvoiceNinjaPlugin.Definition, InvoiceNinjaRig.Approved, default)).Should().Be(1);

        await rig.Connection(disconnecting, tenant).DisconnectAsync(default);

        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NotConnected");
        row.IssueKind.Should().BeNull("a disconnected connection must not keep raising the revocation's attention alert");
        row.IssueProviderCode.Should().BeNull();
        row.IssueRequiresUserAction.Should().BeFalse();
        row.IssueMessage.Should().BeNull();
        row.IssueAt.Should().BeNull();
    }

    [DockerFact]
    public async Task A_disconnect_racing_a_save_reports_the_change_instead_of_failing()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        await using var stale = fixture.CreateDbContext(tenant);
        _ = await stale.ProviderConnections.SingleAsync();   // the disconnect's read, before the other request's write
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(token: Token + "2"), default);

        var act = () => rig.Connection(stale, tenant).DisconnectAsync(default);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Be(InvoiceNinjaConnection.ChangedMessage);
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).Status.Should().Be("Connected", "nothing was written; disconnect again");
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default);
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).Status.Should().Be("NotConnected");
    }

    [DockerFact]
    public async Task A_passing_test_with_an_unchanged_company_does_not_reseal_the_token()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        var before = await fixture.CreateDbContext(tenant).ProviderConnections.Select(x => EF.Property<string?>(x, "BridgeSecrets")).SingleAsync();

        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeTrue();

        (await fixture.CreateDbContext(tenant).ProviderConnections.Select(x => EF.Property<string?>(x, "BridgeSecrets")).SingleAsync())
            .Should().Be(before, "only Configure writes a token; a test keeps the sealed state it read");
    }

    [DockerFact]
    public async Task The_post_ping_recheck_and_save_hold_the_hosts_decision_lock()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig(hostLock: new PostgresPluginHostLock(fixture.ConnectionString));
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var name = PluginHostDecisions.LockName(InvoiceNinjaPlugin.Id, InvoiceNinjaRig.Approved);
        var pinged = false;
        bool? freeDuringRecheck = null;
        rig.Server.Respond = _ =>
        {
            pinged = true;
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };
        rig.Store.BeforeFind = async () =>
        {
            if (pinged && freeDuringRecheck is null)
            {
                // An operator decision arriving now (it takes the same lock before deciding and marking) has to wait for the save.
                await using var probe = await PostgresAdvisoryLock.TryAcquireAsync(fixture.ConnectionString, name);
                freeDuringRecheck = probe is not null;
            }
        };
        var tenant = TestTenantContext.New();

        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);

        freeDuringRecheck.Should().BeFalse("the re-check and the write run under the (plugin, host) lock");
        await using (var after = await PostgresAdvisoryLock.TryAcquireAsync(fixture.ConnectionString, name))
        {
            after.Should().NotBeNull("the lock is released once the row is saved");
        }

        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).Status.Should().Be("Connected", "the normal path still connects");
    }

    [DockerFact]
    public async Task A_revocation_mark_made_during_a_reconnect_is_never_cleared()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        var revocation = new EfPluginHostRevocation(() => [fixture.CreateDbContext(null)], rig.Clock);
        var pinged = false;
        rig.Server.Respond = _ =>
        {
            // The operator's whole decision (decide, then mark every row) lands while the reconnect ping is in flight.
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
            revocation.MarkRevokedAsync(InvoiceNinjaPlugin.Definition, InvoiceNinjaRig.Approved, default).GetAwaiter().GetResult().Should().Be(1);
            pinged = true;
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };
        rig.Store.BeforeFind = () => pinged ? throw new OperationCanceledException("request aborted") : Task.CompletedTask;

        var act = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved, Token + "2"), default);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NeedsAttention", "the operator's decision wins over a concurrent successful ping");
        row.IssueProviderCode.Should().Be(EfPluginHostRevocation.ProviderCode);

        // Without the failure the reconnect re-reads the decision too and keeps the mark.
        rig.Store.BeforeFind = null;
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        rig.Server.Respond = _ =>
        {
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
            revocation.MarkRevokedAsync(InvoiceNinjaPlugin.Definition, InvoiceNinjaRig.Approved, default).GetAwaiter().GetResult();
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };
        var again = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        (await again.Should().ThrowAsync<PluginValidationException>()).Which.Message.Should().Contain("revoked");
        var kept = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        kept.Status.Should().Be("NeedsAttention");
        kept.IssueProviderCode.Should().Be(EfPluginHostRevocation.ProviderCode);
    }

    [DockerFact]
    public async Task Host_revoked_during_a_test_ping_is_not_saved_connected()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        rig.Server.Respond = _ =>
        {
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
            return InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        };

        var test = await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default);

        test.Ok.Should().BeFalse();
        test.Error.Should().Contain("revoked");
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.Status.Should().Be("NeedsAttention");
        row.IssueRequiresUserAction.Should().BeTrue("the connection-attention alert follows the persisted issue");
        (await fixture.CreateDbContext(tenant).ProviderConnections.Select(x => EF.Property<string?>(x, "BridgeSecrets")).SingleAsync())
            .Should().NotBeNull("data and the sealed token are kept, as with an operator revocation");
    }

    [DockerFact]
    public async Task Status_reflects_a_revoked_host_even_when_the_row_says_connected()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(InvoiceNinjaRig.Approved), default);
        var sent = rig.Server.Requests.Count;

        // Revoked, but no revocation scan touched the row (it was saved after the scan).
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).Status.Should().Be("Connected");

        var status = await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default);

        status.State.Should().Be("NeedsAttention");
        status.Connected.Should().BeFalse();
        status.Message.Should().Contain("revoked");
        rig.Server.Requests.Count.Should().Be(sent, "status makes no outbound call");
    }

    [DockerFact]
    public async Task Disconnect_removes_secret_and_keeps_links()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        await using (var seed = fixture.CreateDbContext(tenant))
        {
            seed.Set<ExternalLink>().Add(new ExternalLink
            {
                TenantId = tenant.TenantId,
                PluginId = InvoiceNinjaPlugin.Id,
                Scope = "company",
                RemoteKind = "payment",
                RemoteId = "pay_1",
                LocalKind = "transaction",
                LocalId = Guid.NewGuid(),
                LinkedAt = TestClock.Instant,
            });
            await seed.SaveChangesAsync();
        }

        await rig.Connection(fixture.CreateDbContext(tenant), tenant).DisconnectAsync(default);

        await using var read = fixture.CreateDbContext(tenant);
        var row = await read.ProviderConnections.SingleAsync();
        row.Status.Should().Be("NotConnected");
        row.MemberProviderId.Should().BeEmpty("a later revocation of that host must not flag a disconnected row");
        (await StoredTokenAsync(rig, tenant)).Should().BeEmpty("the token is dropped; a token-free tombstone marks the disconnect");
        (await read.Set<ExternalLink>().CountAsync()).Should().Be(1);
        var status = await rig.Connection(read, tenant).StatusAsync(default);
        status.State.Should().Be("NotConnected");
        status.Message.Should().Contain("delete the API token in Invoice Ninja");
        rig.Server.Requests.Should().ContainSingle("Invoice Ninja has no revocation call; disconnecting sends nothing");
        (await rig.Connection(read, tenant).TestAsync(default)).Ok.Should().BeFalse();
    }

    [DockerFact]
    public async Task Other_tenants_row_is_unreachable()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var a = TestTenantContext.New();
        var b = new TestTenantContext(Guid.NewGuid(), a.UserId);   // same login id, other tenant
        var colleague = new TestTenantContext(a.TenantId);          // same tenant, other login
        await rig.Connection(fixture.CreateDbContext(a), a).ConfigureAsync(Setup(), default);

        foreach (var other in new[] { b, colleague })
        {
            var status = await rig.Connection(fixture.CreateDbContext(other), other).StatusAsync(default);
            status.State.Should().Be("NotConnected");
            status.Company.Should().BeNull();
            (await rig.Connection(fixture.CreateDbContext(other), other).TestAsync(default)).Ok.Should().BeFalse();
            await rig.Connection(fixture.CreateDbContext(other), other).DisconnectAsync(default);
        }

        rig.Server.Requests.Should().ContainSingle();
        (await rig.Connection(fixture.CreateDbContext(a), a).StatusAsync(default)).State.Should().Be("Connected");
        (await StoredTokenAsync(rig, a)).Should().Be(Token, "the others' disconnects only wrote their own (token-free) rows");
    }

    [DockerFact]
    public async Task Two_acting_logins_on_one_tenant_context_have_separate_rows()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        // The API's tenant context carries the tenant id as its user; only the verified acting login tells the two people apart.
        var tenantId = Guid.NewGuid();
        var tenant = new TestTenantContext(tenantId, tenantId);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: first).ConfigureAsync(Setup(), default);

        (await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: second).StatusAsync(default)).State.Should().Be("NotConnected");
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: second).TestAsync(default)).Ok.Should().BeFalse();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: second).DisconnectAsync(default);
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("NotConnected",
            "a request that names no login falls back to the shared per-tenant row, which is not the first login's");
        rig.Server.Requests.Should().ContainSingle();
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: first).StatusAsync(default)).State.Should().Be("Connected");

        await rig.Connection(fixture.CreateDbContext(tenant), tenant, login: second).ConfigureAsync(Setup(), default);
        var rows = await fixture.CreateDbContext(tenant).ProviderConnections.Select(r => r.ProviderName).ToListAsync();
        rows.Should().BeEquivalentTo([$"InvoiceNinja-{first:N}", $"InvoiceNinja-{second:N}"]);
    }

    [DockerFact]
    public async Task Household_owner_may_use_a_local_server_self_hosted_only()
    {
        await fixture.ResetAsync();
        using var selfHosted = new InvoiceNinjaRig(saas: false);
        var tenant = TestTenantContext.New();

        var member = () => selfHosted.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup("http://192.168.1.20"), default);
        (await member.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        await selfHosted.Connection(fixture.CreateDbContext(tenant), tenant, householdOwner: true).ConfigureAsync(Setup("http://192.168.1.20"), default);
        selfHosted.Server.Requests.Should().ContainSingle().Which.RequestUri.Should().Be(new Uri("http://192.168.1.20/api/v1/ping"));

        using var saas = new InvoiceNinjaRig(saas: true);
        var hosted = () => saas.Connection(fixture.CreateDbContext(tenant), tenant, householdOwner: true).ConfigureAsync(Setup("http://192.168.1.20"), default);
        (await hosted.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
        saas.Server.Requests.Should().BeEmpty();

        // The status tells the card the same thing the gate enforces.
        (await selfHosted.Connection(fixture.CreateDbContext(tenant), tenant, householdOwner: true).StatusAsync(default)).LocalNetworkAllowed.Should().BeTrue();
        (await selfHosted.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).LocalNetworkAllowed.Should().BeFalse();
        (await saas.Connection(fixture.CreateDbContext(tenant), tenant, householdOwner: true).StatusAsync(default)).LocalNetworkAllowed.Should().BeFalse();
    }

    [DockerFact]
    public async Task Rejected_token_and_outage_are_reported_by_test_without_throwing()
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);

        rig.Server.Respond = _ => InvoiceNinjaRig.Json(HttpStatusCode.Forbidden, InvoiceNinjaRig.Fixture("ping-401.json"));
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Should().Be(new PluginTestResult(false, null, "Invoice Ninja rejected this token."));
        rig.Server.Respond = _ => InvoiceNinjaRig.Json(HttpStatusCode.ServiceUnavailable, "{}");
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeFalse();

        var configure = () => rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);
        (await configure.Should().ThrowAsync<TransientProviderException>()).Which.Kind.Should().Be(ProviderIssueKind.ProviderUnavailable);
    }

    [DockerTheory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Rejected_token_on_test_marks_needs_attention_until_a_test_passes(HttpStatusCode status)
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);

        rig.Server.Respond = _ => InvoiceNinjaRig.Json(status, InvoiceNinjaRig.Fixture("ping-401.json"));
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeFalse();

        var rejected = await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default);
        rejected.State.Should().Be("NeedsAttention");
        rejected.Connected.Should().BeFalse();
        rejected.Message.Should().Be(InvoiceNinjaConnection.TokenRejectedMessage).And.NotContain(Token);
        var row = await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync();
        row.IssueRequiresUserAction.Should().BeTrue("the connection-attention alert follows the persisted issue");
        (await fixture.CreateDbContext(tenant).ProviderConnections.Select(x => EF.Property<string?>(x, "BridgeSecrets")).SingleAsync())
            .Should().NotBeNull("the sealed state is kept so a passing test can reconnect");

        rig.Server.Respond = _ => InvoiceNinjaRig.Json(HttpStatusCode.OK, InvoiceNinjaRig.Fixture("ping.json"));
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeTrue();
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("Connected");
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).IssueKind.Should().BeNull();
    }

    [DockerTheory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(0)]   // timeout
    public async Task Transient_test_failure_leaves_the_connection_connected(int status)
    {
        await fixture.ResetAsync();
        using var rig = new InvoiceNinjaRig();
        var tenant = TestTenantContext.New();
        await rig.Connection(fixture.CreateDbContext(tenant), tenant).ConfigureAsync(Setup(), default);

        rig.Server.Respond = status == 0
            ? _ => throw new TaskCanceledException("timed out", new TimeoutException())
            : _ => InvoiceNinjaRig.Json((HttpStatusCode)status, "{}");
        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).TestAsync(default)).Ok.Should().BeFalse();

        (await rig.Connection(fixture.CreateDbContext(tenant), tenant).StatusAsync(default)).State.Should().Be("Connected");
        (await fixture.CreateDbContext(tenant).ProviderConnections.SingleAsync()).IssueKind.Should().BeNull();
    }
}
