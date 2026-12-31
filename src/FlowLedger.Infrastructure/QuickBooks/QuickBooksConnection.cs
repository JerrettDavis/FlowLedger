using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.QuickBooks;

internal sealed class QuickBooksConnection(FlowLedgerDbContext db, ITenantContext tenant, IConfiguration config,
    IHttpClientFactory clients, TimeProvider clock) : IQuickBooksConnection
{
    internal const string Purpose = "quickbooks-online";
    private readonly SecretKeyRing _ring = DependencyInjection.SecretsKeyRing(config, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");
    private readonly QuickBooksSetup _server = new(config["QuickBooks:ClientId"] ?? "", config["QuickBooks:ClientSecret"] ?? "",
        config["QuickBooks:RedirectUri"] ?? "", !string.Equals(config["QuickBooks:Environment"], "Production", StringComparison.OrdinalIgnoreCase));
    private readonly bool _allowed = string.IsNullOrWhiteSpace(config["QuickBooks:Enabled"]) ||
        (bool.TryParse(config["QuickBooks:Enabled"], out var on) && on);
    private readonly bool _selfHosted = !string.Equals(config["SAAS_MODE"], "true", StringComparison.OrdinalIgnoreCase)
        && config["SAAS_MODE"] != "1";
    private string Provider => $"QuickBooks-{tenant.UserId:N}";
    private bool Available => _allowed && tenant.UserId != Guid.Empty && tenant.TenantId != Guid.Empty;
    private static bool Valid(QuickBooksSetup app) =>
        !string.IsNullOrWhiteSpace(app.ClientId) && app.ClientId.Length <= 256 && !app.ClientId.Any(char.IsWhiteSpace)
        && !app.ClientId.Contains(':') && !string.IsNullOrWhiteSpace(app.ClientSecret) && app.ClientSecret.Length <= 512
        && !app.ClientSecret.Any(char.IsWhiteSpace) && Uri.TryCreate(app.RedirectUri, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (app.Sandbox && uri.Scheme == "http" && uri.IsLoopback))
        && uri.AbsolutePath == "/quickbooks/callback" && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;

    private QuickBooksSetup _app = null!;
    private sealed record Grant(string Realm, string Access, string Refresh, DateTimeOffset Expires);
    private sealed record Link(Guid Owner, string Client, bool Sandbox, Grant? Grant = null, string? State = null, DateTimeOffset Deadline = default, QuickBooksSetup? Personal = null);

    private async Task<(ProviderConnectionRecord Row, Link Link)> LoadAsync(CancellationToken ct)
    {
        if (!Available || !_ring.CanSeal)
        {
            throw new BooksConnectionException("QuickBooks is disabled.");
        }
        var provider = Provider;
        var row = await db.ProviderConnections.SingleOrDefaultAsync(x => x.ProviderName == provider && x.TenantId == tenant.TenantId, ct)
            ?? ProviderConnectionRecord.Create(tenant.TenantId, provider, "quickbooks", "QuickBooks Online", "Pending", clock.GetUtcNow());
        var stored = db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue;
        if (stored is null)
        {
            _app = _server;
            return (row, new Link(tenant.UserId, _server.ClientId, _server.Sandbox));
        }
        var json = SecretBox.Open(stored, _ring, SecretBox.Aad(tenant.TenantId, Purpose, row.Id));
        var link = json is null ? null : JsonSerializer.Deserialize<Link>(json);
        if (link?.Personal != null && !_selfHosted)
        {
            throw new BooksConnectionException("Personal Intuit apps are disabled on this installation.");
        }
        _app = link?.Personal ?? _server;
        if (link is null || link.Owner != tenant.UserId || link.Client != _app.ClientId || link.Sandbox != _app.Sandbox)
        {
            throw new BooksConnectionException("QuickBooks credentials do not match this configuration.");
        }
        return (row, link);
    }

    private async Task SaveAsync(ProviderConnectionRecord row, Link link, CancellationToken ct)
    {
        if (db.Entry(row).State == EntityState.Detached)
        {
            db.ProviderConnections.Add(row);
        }
        db.Entry(row).Property(x => x.Status).CurrentValue = link.Grant is null ? "Pending" : "Connected";
        db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
            SecretBox.SealV2(JsonSerializer.Serialize(link), _ring, SecretBox.Aad(tenant.TenantId, Purpose, row.Id));
        await db.SaveChangesAsync(ct);
    }

    public async Task<QuickBooksStatus> StatusAsync(CancellationToken ct)
    {
        var canConfigure = Available && _selfHosted && !Valid(_server);
        if (!Available || !_ring.CanSeal || (!_selfHosted && !Valid(_server)))
        {
            return new(false, null, true, canConfigure, Available && _selfHosted && !_ring.CanSeal);
        }
        var (_, link) = await LoadAsync(ct);
        return new(Valid(_app), link.Grant?.Realm, _app.Sandbox, canConfigure, false, link.Personal != null);
    }

    public async Task ConfigureAsync(QuickBooksSetup setup, CancellationToken ct)
    {
        if (!_selfHosted || Valid(_server))
        {
            throw new BooksConnectionException("This installation manages Intuit credentials on the server.");
        }
        if (!Valid(setup))
        {
            throw new BooksValidationException("Check both Intuit keys and the callback URL. Production requires HTTPS.");
        }
        var (row, link) = await LoadAsync(ct);
        if (link.Grant != null)
        {
            throw new BooksConnectionException("Disconnect the current company before changing Intuit apps.");
        }
        await SaveAsync(row, new Link(tenant.UserId, setup.ClientId, setup.Sandbox, Personal: setup), ct);
    }

    public async Task<Uri> BeginAsync(CancellationToken ct)
    {
        var (row, link) = await LoadAsync(ct);
        if (!Valid(_app))
        {
            throw new BooksConnectionException("Set up an Intuit app first.");
        }
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await SaveAsync(row, link with { State = state, Deadline = clock.GetUtcNow().AddMinutes(10) }, ct);
        return new Uri("https://appcenter.intuit.com/connect/oauth2?response_type=code&scope=com.intuit.quickbooks.accounting" +
            $"&client_id={Uri.EscapeDataString(_app.ClientId)}&redirect_uri={Uri.EscapeDataString(_app.RedirectUri)}&state={state}");
    }

    public async Task<bool> CompleteAsync(QuickBooksCallback callback, CancellationToken ct)
    {
        var (row, link) = await LoadAsync(ct);
        if (link.State is null || callback.State != link.State || clock.GetUtcNow() >= link.Deadline ||
            string.IsNullOrWhiteSpace(callback.Code) || string.IsNullOrEmpty(callback.RealmId) ||
            !callback.RealmId.All(char.IsAsciiDigit) || (link.Grant is { } old && old.Realm != callback.RealmId))
        {
            return false;
        }
        link = link with { State = null };
        await SaveAsync(row, link, ct);
        var grant = await ExchangeAsync(callback.RealmId, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = callback.Code,
            ["redirect_uri"] = _app.RedirectUri
        }, ct);
        await SaveAsync(row, link with { Grant = grant }, ct);
        return true;
    }

    private HttpRequestMessage Request(Uri uri, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_app.ClientId}:{_app.ClientSecret}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<Grant> ExchangeAsync(string realm, Dictionary<string, string> fields, CancellationToken ct)
    {
        using var client = clients.CreateClient(Purpose);
        using var request = Request(new Uri("https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer"), new FormUrlEncodedContent(fields));
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var access = json.GetProperty("access_token").GetString();
        var refresh = json.GetProperty("refresh_token").GetString();
        if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh))
        {
            throw new InvalidDataException("Intuit omitted credentials.");
        }
        return new Grant(realm, access, refresh, clock.GetUtcNow().AddSeconds(json.GetProperty("expires_in").GetInt32()));
    }

    internal async Task<(string Realm, string Token, bool Sandbox)> AuthorizeAsync(CancellationToken ct)
    {
        var (row, link) = await LoadAsync(ct);
        var grant = link.Grant ?? throw new BooksConnectionException("Connect QuickBooks first.");
        if (grant.Expires > clock.GetUtcNow().AddMinutes(2))
        {
            return (grant.Realm, grant.Access, _app.Sandbox);
        }

        // Lock only refreshes. Another API replica may have rotated this grant since LoadAsync.
        // Keep the exchange result across a transient database retry to avoid replaying the refresh.
        Grant? rotated = null;
        string? exchangedToken = null;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM provider_connections WHERE tenant_id = {tenant.TenantId} AND id = {row.Id} FOR UPDATE", ct);
            await db.Entry(row).ReloadAsync(ct);
            var (currentRow, current) = await LoadAsync(ct);
            var active = current.Grant ?? throw new BooksConnectionException("Connect QuickBooks first.");
            if (active.Expires <= clock.GetUtcNow().AddMinutes(2))
            {
                if (rotated is null || exchangedToken != active.Refresh)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    rotated = await ExchangeAsync(active.Realm, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = active.Refresh }, deadline.Token);
                    exchangedToken = active.Refresh;
                }
                active = rotated;
                await SaveAsync(currentRow, current with { Grant = active }, ct);
            }
            await transaction.CommitAsync(ct);
            return (active.Realm, active.Access, _app.Sandbox);
        });
    }
    public async Task DisconnectAsync(CancellationToken ct)
    {
        var (row, link) = await LoadAsync(ct);
        if (link.Grant is { } grant)
        {
            using var client = clients.CreateClient(Purpose);
            using var request = Request(new Uri("https://developer.api.intuit.com/v2/oauth2/tokens/revoke"), JsonContent.Create(new { token = grant.Refresh }));
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
        if (db.Entry(row).State != EntityState.Detached)
        {
            db.ProviderConnections.Remove(row);
            await db.SaveChangesAsync(ct);
        }
    }
}
