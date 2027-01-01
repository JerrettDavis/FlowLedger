using System.Text;
using System.Text.Json;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure.InvoiceNinja;

/// <summary>
/// One login's Invoice Ninja connection (scoped, keyed by <see cref="InvoiceNinjaPlugin.Id"/>). Stored like <c>QuickBooksConnection</c>: one
/// <c>provider_connections</c> row per acting login (<c>InvoiceNinja-{login:N}</c>, tenant-filtered; see <see cref="Login"/>), the state <c>{Owner, BaseUrl, Token, Company}</c>
/// sealed in <c>bridge_secrets</c> bound to tenant, purpose and row, and the normalised origin in plaintext <c>member_provider_id</c> so a host
/// revocation (<see cref="EfPluginHostRevocation"/>) can find it. The token is write-only: it is validated, sealed and sent as a header to the
/// approved origin, and never logged, echoed, put in an exception or returned in a status.
/// <para>Configure order: token rules, base URL rules, the host gate, an authenticated ping, seal and save, then the host gate again (a host
/// revoked while the ping was in flight leaves the row needing attention, not Connected). A host still waiting for operator
/// approval is saved as HostPending without any call (the transport refuses it until approved, so the token is not sent anywhere).</para>
/// </summary>
internal sealed class InvoiceNinjaConnection(FlowLedgerDbContext db, ITenantContext tenant, IConfiguration config, IOptionsMonitor<InvoiceNinjaOptions> options,
    InvoiceNinjaClient client, IntegrationHostGate gate, IPluginActor actor, TimeProvider clock) : IPluginConnection
{
    public const int MaxTokenLength = 512;
    private const string Connected = "Connected";
    private const string Pending = "Pending";
    private const string NotConnected = "NotConnected";
    private const string DisconnectedMessage = "Disconnected. Invoice Ninja cannot revoke API tokens from here: delete the API token in Invoice Ninja "
        + "(Settings > Account Management > Integrations > API tokens) so it can no longer be used.";

    /// <summary>Shown after a test whose token Invoice Ninja refused (401/403). Fixed text: never the token or the server's answer.</summary>
    public const string TokenRejectedMessage = "Invoice Ninja rejected the saved API token. Create a new token in Invoice Ninja "
        + "(Settings > Account Management > Integrations > API tokens) and connect again.";

    private static readonly PluginDescriptor Plugin = InvoiceNinjaPlugin.Definition;
    private readonly SecretKeyRing _ring = DependencyInjection.SecretsKeyRing(config, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");

    /// <summary>
    /// The login this connection belongs to: the verified acting login (<see cref="IPluginActor.LoginId"/>, the API's <c>X-Login-Id</c>) when the
    /// request names one, otherwise the tenant context's user. In the API that fallback is the tenant id (<c>HeaderTenantContext</c>), so a request
    /// that names no login shares one per-tenant row; with tenant roles on such a request is refused before it gets here. It keys both the row
    /// and the sealed state's owner check, so two logins of one tenant never see, test, replace or disconnect each other's token.
    /// </summary>
    private Guid Login => actor.LoginId ?? tenant.UserId;

    private string Provider => $"{Plugin.ProviderPrefix}{Login:N}";
    private bool HasActor => Login != Guid.Empty && tenant.TenantId != Guid.Empty;

    /// <summary><c>InvoiceNinja:CallsPaused</c>, read live (the same value the connector call guard on the plugin clients reads).</summary>
    public bool CallsPaused => options.CurrentValue.CallsPaused;

    /// <summary>The sealed state. <see cref="PrintMembers"/> leaves the token out of <c>ToString()</c>.</summary>
    private sealed record State(Guid Owner, string BaseUrl, string Token, string? Company)
    {
        private bool PrintMembers(StringBuilder builder)
        {
            builder.Append("Owner = ").Append(Owner).Append(", BaseUrl = ").Append(BaseUrl).Append(", Company = ").Append(Company);
            return true;
        }
    }

    public async Task<PluginStatus> StatusAsync(CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled)
        {
            return new(Plugin.Id, false, false, null, null, "Disabled", "Invoice Ninja is turned off on this installation.");
        }

        if (!_ring.CanSeal)
        {
            return new(Plugin.Id, false, false, null, null, "Disabled", "Invoice Ninja needs an encryption key on this installation before a token can be stored.");
        }

        var (row, state) = HasActor ? await LoadAsync(ct) : (null, null);
        if (row is null || row.Status == NotConnected)
        {
            return new(Plugin.Id, true, false, null, null, "NotConnected", row is null ? null : DisconnectedMessage);
        }

        if (state is null)
        {
            return new(Plugin.Id, true, false, null, null, "NeedsAttention", "The saved connection can't be read on this installation. Connect again.");
        }

        // A Connected row reports the host's current approval (a store lookup, never an outbound call): a connection saved just after a
        // revocation scan still shows the revocation, not Connected.
        if (row.Status == Connected && await gate.CheckAsync(Plugin, state.BaseUrl, await actor.IsHouseholdOwnerAsync(ct), ct) is { Allowed: false } denied)
        {
            return denied.Status == HostStatus.Pending
                ? new(Plugin.Id, true, false, null, state.BaseUrl, "HostPending", denied.Reason)
                : new(Plugin.Id, true, false, state.Company, state.BaseUrl, "NeedsAttention", denied.Reason ?? "This server is not allowed any more.");
        }

        return row.Status switch
        {
            Connected => new(Plugin.Id, true, true, state.Company, state.BaseUrl, "Connected", null),
            Pending => new(Plugin.Id, true, false, null, state.BaseUrl, "HostPending",
                "This server is waiting for an operator to approve it. Nothing is sent to it until then; test the connection once it is approved."),
            _ => new(Plugin.Id, true, false, state.Company, state.BaseUrl, "NeedsAttention", row.IssueMessage ?? "Test the connection or connect again."),
        };
    }

    public async Task ConfigureAsync(PluginSetup setup, CancellationToken ct)
    {
        EnsureAvailable();
        var token = ValidToken(setup.Token);
        var owner = await actor.IsHouseholdOwnerAsync(ct);
        if (!IntegrationUrl.TryValidate(setup.BaseUrl, owner, out _, out var urlError))
        {
            throw new PluginValidationException("baseUrl", urlError ?? "Enter the address of your Invoice Ninja server.");
        }

        var check = await gate.CheckAsync(Plugin, setup.BaseUrl, owner, ct);
        if (!check.Allowed || check.Normalized is null)
        {
            if (check is { Status: HostStatus.Pending, Normalized: { } waiting })
            {
                await SaveAsync(new State(Login, waiting, token, null), Pending, ct);
                return;
            }

            throw new PluginValidationException("baseUrl", check.Reason ?? "This server is not allowed.");
        }

        InvoiceNinjaPing ping;
        try
        {
            ping = await client.PingAsync(check.Normalized, token, owner, ct);
        }
        catch (PluginHostBlockedException ex)
        {
            throw new PluginValidationException("baseUrl", ex.Message);
        }

        if (await SaveConnectedAsync(new State(Login, check.Normalized, token, ping.Company), owner, ct) is { } lost)
        {
            throw new PluginValidationException("baseUrl", lost);
        }
    }

    public async Task<PluginTestResult> TestAsync(CancellationToken ct)
    {
        EnsureAvailable();
        var (row, state) = await LoadAsync(ct);
        if (row is null || state is null || row.Status == NotConnected)
        {
            return new(false, null, "Connect Invoice Ninja first.");
        }

        try
        {
            var owner = await actor.IsHouseholdOwnerAsync(ct);
            var ping = await client.PingAsync(state.BaseUrl, state.Token, owner, ct);
            return await SaveConnectedAsync(state with { Company = ping.Company }, owner, ct) is { } lost
                ? new(false, null, lost)
                : new(true, ping.Company, null);
        }
        catch (PluginHostBlockedException ex)
        {
            return new(false, null, ex.Message);
        }
        catch (PluginValidationException ex) when (ex.Field == "token")
        {
            // A refused token is not transient: the row stops reporting Connected until a test passes (which clears the issue).
            await MarkTokenRejectedAsync(row, ct);
            return new(false, null, ex.Message);
        }
        catch (PluginValidationException ex)
        {
            return new(false, null, ex.Message);
        }
        catch (ProviderException ex)
        {
            return new(false, null, ex.Message);
        }
    }

    /// <summary>Drops the sealed token and the host binding; the row (status NotConnected) and every external link stay. No call is made.</summary>
    public async Task DisconnectAsync(CancellationToken ct)
    {
        EnsureAvailable();
        if (await FindRowAsync(ct) is not { } row)
        {
            return;
        }

        var now = clock.GetUtcNow();
        db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue = null;
        row.ResolveMember(string.Empty, now);
        row.UpdateStatus(NotConnected, now);
        ClearIssue(row);
        await db.SaveChangesAsync(ct);
    }

    private void EnsureAvailable()
    {
        if (!options.CurrentValue.Enabled || !_ring.CanSeal || !HasActor)
        {
            throw new NotFoundException("Invoice Ninja is not available on this installation.");
        }
    }

    /// <summary>Trimmed, non-empty, at most 512 characters, no whitespace or control characters anywhere. The message never repeats the value.</summary>
    private static string ValidToken(string? raw)
    {
        var token = raw?.Trim() ?? string.Empty;
        if (token.Length == 0)
        {
            throw new PluginValidationException("token", "Enter the API token from Invoice Ninja.");
        }

        if (token.Length > MaxTokenLength)
        {
            throw new PluginValidationException("token", $"An Invoice Ninja token is at most {MaxTokenLength} characters.");
        }

        if (token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new PluginValidationException("token", "The token must not contain spaces, line breaks or control characters.");
        }

        return token;
    }

    private Task<ProviderConnectionRecord?> FindRowAsync(CancellationToken ct)
    {
        var provider = Provider;
        return db.ProviderConnections.SingleOrDefaultAsync(x => x.ProviderName == provider && x.TenantId == tenant.TenantId, ct);
    }

    /// <summary>The row and its state; the state is null when there is none, it does not open with this key, or it belongs to another login.</summary>
    private async Task<(ProviderConnectionRecord? Row, State? State)> LoadAsync(CancellationToken ct)
    {
        var row = await FindRowAsync(ct);
        var stored = row is null ? null : db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue;
        if (row is null || stored is null)
        {
            return (row, null);
        }

        try
        {
            var json = SecretBox.Open(stored, _ring, SecretBox.Aad(tenant.TenantId, Plugin.SecretPurpose, row.Id));
            var state = json is null ? null : JsonSerializer.Deserialize<State>(json);
            return (row, state is not null && state.Owner == Login && !string.IsNullOrEmpty(state.Token) ? state : null);
        }
        catch (JsonException)
        {
            return (row, null);
        }
    }

    private async Task SaveAsync(State state, string status, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = await FindRowAsync(ct);
        if (row is null)
        {
            row = ProviderConnectionRecord.Create(tenant.TenantId, Provider, state.BaseUrl, Plugin.DisplayName, status, now);
            db.ProviderConnections.Add(row);
        }

        row.ResolveMember(state.BaseUrl, now);
        row.UpdateStatus(status, now);
        ClearIssue(row);
        db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
            SecretBox.SealV2(JsonSerializer.Serialize(state), _ring, SecretBox.Aad(tenant.TenantId, Plugin.SecretPurpose, row.Id));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Saves a connection whose authenticated ping just passed, then asks the gate again. The host can be rejected or revoked while the ping is in
    /// flight: the revocation commits its decision before it scans for connections, so either its scan finds this row or this re-check sees the
    /// decision. A host that lost its approval turns the row into the same NeedsAttention issue a revocation writes (sealed state kept) and the
    /// gate's reason is returned; null means connected.
    /// </summary>
    private async Task<string?> SaveConnectedAsync(State state, bool owner, CancellationToken ct)
    {
        await SaveAsync(state, Connected, ct);
        var check = await gate.CheckAsync(Plugin, state.BaseUrl, owner, ct);
        if (check.Allowed)
        {
            return null;
        }

        var row = await FindRowAsync(ct) ?? throw new InvalidOperationException("The connection row was just saved.");
        if (check.Status == HostStatus.Pending)
        {
            row.UpdateStatus(Pending, clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
        }
        else
        {
            await MarkHostNotApprovedAsync(row, state.BaseUrl, ct);
        }

        return check.Reason ?? "This server is not allowed any more.";
    }

    /// <summary>The issue <see cref="EfPluginHostRevocation"/> writes for a host that lost its approval: NeedsAttention, Disconnected, user action required.</summary>
    private async Task MarkHostNotApprovedAsync(ProviderConnectionRecord row, string host, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        row.UpdateStatus(EfPluginHostRevocation.Status, now);
        var entry = db.Entry(row);
        entry.Property(x => x.IssueKind).CurrentValue = EfPluginHostRevocation.IssueKind;
        entry.Property(x => x.IssueMessage).CurrentValue = EfPluginHostRevocation.Message(Plugin, host);
        entry.Property(x => x.IssueRetryable).CurrentValue = false;
        entry.Property(x => x.IssueRequiresUserAction).CurrentValue = true;
        entry.Property(x => x.IssueRetryAfter).CurrentValue = null;
        entry.Property(x => x.IssueAt).CurrentValue = now;
        entry.Property(x => x.IssueProviderCode).CurrentValue = EfPluginHostRevocation.ProviderCode;
        entry.Property(x => x.IssueRepairRef).CurrentValue = null;
        entry.Property(x => x.IssueInformational).CurrentValue = false;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>ADR 0018 issue for a refused token: NeedsAttention, user action required, not retryable. The sealed state is kept.</summary>
    private async Task MarkTokenRejectedAsync(ProviderConnectionRecord row, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        row.UpdateStatus(EfPluginHostRevocation.Status, now);
        var entry = db.Entry(row);
        entry.Property(x => x.IssueKind).CurrentValue = nameof(ProviderIssueKind.InvalidCredentials);
        entry.Property(x => x.IssueMessage).CurrentValue = TokenRejectedMessage;
        entry.Property(x => x.IssueRetryable).CurrentValue = false;
        entry.Property(x => x.IssueRequiresUserAction).CurrentValue = true;
        entry.Property(x => x.IssueRetryAfter).CurrentValue = null;
        entry.Property(x => x.IssueAt).CurrentValue = now;
        entry.Property(x => x.IssueProviderCode).CurrentValue = "token_rejected";
        entry.Property(x => x.IssueRepairRef).CurrentValue = null;
        entry.Property(x => x.IssueInformational).CurrentValue = false;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A saved, working connection (or a disconnect) clears an earlier issue such as a host revocation.</summary>
    private void ClearIssue(ProviderConnectionRecord row)
    {
        var entry = db.Entry(row);
        entry.Property(x => x.IssueKind).CurrentValue = null;
        entry.Property(x => x.IssueMessage).CurrentValue = null;
        entry.Property(x => x.IssueRetryable).CurrentValue = false;
        entry.Property(x => x.IssueRequiresUserAction).CurrentValue = false;
        entry.Property(x => x.IssueRetryAfter).CurrentValue = null;
        entry.Property(x => x.IssueAt).CurrentValue = null;
        entry.Property(x => x.IssueProviderCode).CurrentValue = null;
        entry.Property(x => x.IssueRepairRef).CurrentValue = null;
        entry.Property(x => x.IssueInformational).CurrentValue = false;
        entry.Property(x => x.ConsecutiveFailures).CurrentValue = 0;
    }
}
