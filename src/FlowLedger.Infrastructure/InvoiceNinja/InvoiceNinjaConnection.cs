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
/// <para>Configure order: token rules, base URL rules, the host gate, an authenticated ping, then, under the host's <see cref="IPluginHostLock"/>
/// (the lock an operator decision and its revocation scan hold too), the host gate again and one write whose status follows that re-read
/// decision. A host revoked while the ping was in flight therefore leaves the row needing attention with the revocation issue, never Connected, and
/// a revocation mark is never cleared by a save that raced it. A host still waiting for operator approval is saved as HostPending without any
/// call (the transport refuses it until approved, so the token is not sent anywhere).</para>
/// </summary>
internal sealed class InvoiceNinjaConnection(FlowLedgerDbContext db, ITenantContext tenant, IConfiguration config, IOptionsMonitor<InvoiceNinjaOptions> options,
    InvoiceNinjaClient client, IntegrationHostGate gate, IPluginActor actor, IPluginHostLock hostLock, TimeProvider clock) : IPluginConnection
{
    public const int MaxTokenLength = 512;
    private const string Connected = "Connected";
    private const string Pending = "Pending";
    private const string NotConnected = "NotConnected";

    /// <summary>Not a stored status: asks <see cref="SaveCheckedAsync"/> to record the refused-token issue (NeedsAttention).</summary>
    private const string TokenRejected = "TokenRejected";
    private const string DisconnectedMessage = "Disconnected. Invoice Ninja cannot revoke API tokens from here: delete the API token in Invoice Ninja "
        + "(Settings > Account Management > Integrations > API tokens) so it can no longer be used.";

    /// <summary>Shown after a test whose token Invoice Ninja refused (401/403). Fixed text: never the token or the server's answer.</summary>
    public const string TokenRejectedMessage = "Invoice Ninja rejected the saved API token. Create a new token in Invoice Ninja "
        + "(Settings > Account Management > Integrations > API tokens) and connect again.";

    /// <summary>A save refused because the row changed after it was read (a disconnect or another setup while the ping was in flight).</summary>
    public const string ChangedMessage = "The Invoice Ninja connection changed while this request was running (for example it was disconnected). "
        + "Nothing was saved. Try again.";

    private static readonly PluginDescriptor Plugin = InvoiceNinjaPlugin.Definition;

    private static readonly string[] IssueColumns =
    [
        nameof(ProviderConnectionRecord.IssueKind), nameof(ProviderConnectionRecord.IssueMessage), nameof(ProviderConnectionRecord.IssueRetryable),
        nameof(ProviderConnectionRecord.IssueRequiresUserAction), nameof(ProviderConnectionRecord.IssueRetryAfter), nameof(ProviderConnectionRecord.IssueAt),
        nameof(ProviderConnectionRecord.IssueProviderCode), nameof(ProviderConnectionRecord.IssueRepairRef), nameof(ProviderConnectionRecord.IssueInformational),
        nameof(ProviderConnectionRecord.ConsecutiveFailures), nameof(ProviderConnectionRecord.Status),
    ];
    private readonly SecretKeyRing _ring = DependencyInjection.SecretsKeyRing(config, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");

    /// <summary>
    /// The login this connection belongs to: the verified acting login (<see cref="IPluginActor.LoginId"/>, the API's <c>X-Login-Id</c>) when the
    /// request names one, otherwise the tenant context's user. A context whose user is just the tenant id (the API's <c>HeaderTenantContext</c>
    /// for a request that names no login) names no person, so it maps to <see cref="SharedLogin"/>: one per-tenant row whose identity does not
    /// follow the ledger tenant id, which a re-key changes (the rows, the provider-name suffix and <c>State.Owner</c> would otherwise point at the
    /// old id). With tenant roles on, a request without a login is refused before it gets here. It keys both the row and the sealed state's
    /// owner check, so two logins of one tenant never see, test, replace or disconnect each other's token.
    /// </summary>
    private Guid Login => actor.LoginId ?? (tenant.UserId == tenant.TenantId ? SharedLogin : tenant.UserId);

    /// <summary>The fixed identity of a tenant's shared (login-less) connection: never a tenant or login id, so it survives a re-key.</summary>
    internal static readonly Guid SharedLogin = new("5a7ed000-1e55-4000-8000-00000000c0de");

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

    /// <summary>Whether the row existed and its sealed state (ciphertext) when a request read it, before any outbound call.</summary>
    private sealed record Snapshot(bool Exists, string? Secret);

    /// <summary>The connection's state, plus whether the acting login may connect a local-network server directly (the gate's own rule).</summary>
    public async Task<PluginStatus> StatusAsync(CancellationToken ct)
    {
        var status = await CurrentStatusAsync(ct);
        return status.Enabled ? status with { LocalNetworkAllowed = gate.AllowsLocalNetwork(Plugin, await actor.IsHouseholdOwnerAsync(ct)) } : status;
    }

    private async Task<PluginStatus> CurrentStatusAsync(CancellationToken ct)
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

        // What the row holds before any call: the save only goes ahead if nobody (a disconnect, another setup) changed it meanwhile.
        var before = await SnapshotAsync(ct);
        var check = await gate.CheckAsync(Plugin, setup.BaseUrl, owner, ct);
        if (!check.Allowed || check.Normalized is null)
        {
            if (check is { Status: HostStatus.Pending, Normalized: { } waiting })
            {
                if (await SaveCheckedAsync(new State(Login, waiting, token, null), Pending, owner, before, reseal: true, ct) is { } refused)
                {
                    throw new PluginValidationException(refused == ChangedMessage ? "connection" : "baseUrl", refused);
                }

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

        if (await SaveCheckedAsync(new State(Login, check.Normalized, token, ping.Company), Connected, owner, before, reseal: true, ct) is { } lost)
        {
            throw new PluginValidationException(lost == ChangedMessage ? "connection" : "baseUrl", lost);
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

        var before = new Snapshot(true, db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue);
        try
        {
            var owner = await actor.IsHouseholdOwnerAsync(ct);
            var ping = await client.PingAsync(state.BaseUrl, state.Token, owner, ct);

            // A test never writes a token: the sealed state it read is kept, re-sealed only to record a changed company name.
            return await SaveCheckedAsync(state with { Company = ping.Company }, Connected, owner, before, reseal: ping.Company != state.Company, ct) is { } lost
                ? new(false, null, lost)
                : new(true, ping.Company, null);
        }
        catch (PluginHostBlockedException ex)
        {
            return new(false, null, ex.Message);
        }
        catch (PluginValidationException ex) when (ex.Field == "token")
        {
            // A refused token is not transient: the row stops reporting Connected until a test passes (which clears the issue). Recorded like a
            // passing test, under the host lock after the decision is re-read: a host revoked while the ping was in flight keeps (or gets) the
            // revocation's issue instead, and a row changed since it was read (for example a disconnect) is not written at all.
            return new(false, null, await SaveCheckedAsync(state, TokenRejected, await actor.IsHouseholdOwnerAsync(ct), before, reseal: false, ct) ?? ex.Message);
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

    /// <summary>
    /// Drops the sealed token and the host binding; the row (status NotConnected) and every external link stay. No call is made. The token is
    /// replaced by a freshly sealed token-free tombstone rather than null: the seal is randomised, so every disconnect changes <c>bridge_secrets</c>
    /// (the row's concurrency token), and a disconnect with no row yet creates a NotConnected one. A setup or test that read the row before its
    /// ping therefore always sees that a disconnect happened meanwhile and saves nothing, even for a row that was already disconnected.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken ct)
    {
        EnsureAvailable();
        var now = clock.GetUtcNow();
        var row = await FindRowAsync(ct);
        if (row is null)
        {
            row = ProviderConnectionRecord.Create(tenant.TenantId, Provider, string.Empty, Plugin.DisplayName, NotConnected, now);
            db.ProviderConnections.Add(row);
        }

        db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
            SecretBox.SealV2(JsonSerializer.Serialize(new State(Login, string.Empty, string.Empty, null)), _ring, SecretBox.Aad(tenant.TenantId, Plugin.SecretPurpose, row.Id));
        row.ResolveMember(string.Empty, now);
        row.UpdateStatus(NotConnected, now);
        ClearIssue(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
            || ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Another request saved the connection between this read and this write: nothing was removed, so say so instead of failing.
            db.ChangeTracker.Clear();
            throw new PluginValidationException("connection", ChangedMessage);
        }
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

    private async Task<Snapshot> SnapshotAsync(CancellationToken ct) =>
        await FindRowAsync(ct) is { } row ? new Snapshot(true, db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue) : new Snapshot(false, null);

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

    /// <summary>
    /// Saves a connection under the host's <see cref="IPluginHostLock"/>, the lock an operator decision holds while it decides and marks every
    /// connection to the host. Inside it the gate is asked again and the row is re-read from the database (a row tracked since before the ping
    /// would let a change-tracked write skip the columns a revocation scan just set), then exactly one write follows the decision:
    /// <list type="bullet">
    /// <item>still allowed: <paramref name="wanted"/> (Connected after a passing ping, Pending for a host awaiting approval), any earlier issue cleared;
    /// or, for <see cref="TokenRejected"/>, the refused-token issue;</item>
    /// <item>now pending: Pending (no call is made until it is approved);</item>
    /// <item>rejected or revoked: for a ping that passed, the same NeedsAttention issue the revocation writes (sealed state kept, so the connection
    /// alert fires); for a Pending save, nothing is written. An issue a revocation set is never cleared.</item>
    /// </list>
    /// Nothing is written before the decision is read, so a failed or cancelled re-check leaves the row as it was. The write also only goes ahead if
    /// the row is still what the request read before its ping (<paramref name="before"/>): a disconnect or another setup in between wins, and
    /// <see cref="ChangedMessage"/> is returned with nothing written. That is enforced atomically by the concurrency token on the sealed state
    /// (<c>UPDATE ... WHERE bridge_secrets = @read</c>), not only by the comparison after the reload. <paramref name="reseal"/> false keeps the
    /// sealed state exactly as read (a test never writes a token). Returns the gate's reason when the row could not be saved as
    /// <paramref name="wanted"/> (a Pending save of a still-pending host is not a failure), null otherwise.
    /// </summary>
    private async Task<string?> SaveCheckedAsync(State state, string wanted, bool owner, Snapshot before, bool reseal, CancellationToken ct)
    {
        await using (await hostLock.AcquireAsync(Plugin.Id, state.BaseUrl, ct))
        {
            var check = await gate.CheckAsync(Plugin, state.BaseUrl, owner, ct);
            if (!check.Allowed && check.Status != HostStatus.Pending && wanted == Pending)
            {
                return check.Reason ?? "This server is not allowed.";
            }

            var now = clock.GetUtcNow();
            var row = await FindRowAsync(ct);
            if (row is not null)
            {
                await db.Entry(row).ReloadAsync(ct);   // current values, and the concurrency token's original value, from the database
                if (db.Entry(row).State == EntityState.Detached)
                {
                    row = null;   // deleted meanwhile
                }
            }

            if ((row is not null) != before.Exists || (row is not null && db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue != before.Secret))
            {
                return ChangedMessage;
            }

            if (row is null)
            {
                row = ProviderConnectionRecord.Create(tenant.TenantId, Provider, state.BaseUrl, Plugin.DisplayName, wanted, now);
                db.ProviderConnections.Add(row);
                reseal = true;
            }

            row.ResolveMember(state.BaseUrl, now);
            if (reseal)
            {
                db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
                    SecretBox.SealV2(JsonSerializer.Serialize(state), _ring, SecretBox.Aad(tenant.TenantId, Plugin.SecretPurpose, row.Id));
            }

            if (check.Allowed && wanted == TokenRejected)
            {
                MarkTokenRejected(row, now);
            }
            else if (check.Allowed || check.Status == HostStatus.Pending)
            {
                row.UpdateStatus(check.Allowed ? wanted : Pending, now);
                ClearIssue(row);
            }
            else
            {
                MarkHostNotApproved(row, state.BaseUrl, now);
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
                || ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                db.ChangeTracker.Clear();
                return ChangedMessage;   // disconnected, replaced or created by another request between the reload and this write
            }

            return check.Allowed || wanted == Pending ? null : check.Reason ?? "This server is not allowed any more.";
        }
    }

    /// <summary>The issue <see cref="EfPluginHostRevocation"/> writes for a host that lost its approval: NeedsAttention, Disconnected, user action required.</summary>
    private void MarkHostNotApproved(ProviderConnectionRecord row, string host, DateTimeOffset now)
    {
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
    }

    /// <summary>ADR 0018 issue for a refused token: NeedsAttention, user action required, not retryable. The sealed state is kept.</summary>
    private void MarkTokenRejected(ProviderConnectionRecord row, DateTimeOffset now)
    {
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
    }

    /// <summary>
    /// A saved, working connection (or a disconnect) clears an earlier issue such as a host revocation. Every issue column is written explicitly,
    /// even when the tracked value was already clear: a revocation can set them in the database after this request read the row (it does not
    /// change the sealed state, so the concurrency check lets the write through), and EF would otherwise skip the "unchanged" columns and keep it.
    /// </summary>
    private void ClearIssue(ProviderConnectionRecord row)
    {
        var entry = db.Entry(row);
        if (entry.State is EntityState.Unchanged or EntityState.Modified)
        {
            foreach (var column in IssueColumns)
            {
                entry.Property(column).IsModified = true;
            }
        }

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
