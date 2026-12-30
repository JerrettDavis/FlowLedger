using System.Text.Json;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.SimpleFin;

internal sealed partial class SimpleFinBridgeStore(
    FlowLedgerDbContext db, IUserDirectory directory, ITenantContext tenant, IConfiguration configuration,
    TimeProvider clock, ILogger<SimpleFinBridgeStore> logger)
{
    internal const string Purpose = "simplefin-bridges";
    private readonly SecretKeyRing _ring = DependencyInjection.SecretsKeyRing(configuration,
        "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");

    internal sealed class Bridge
    {
        public required Guid NamespaceId { get; init; }
        public required string Url { get; init; }
        // Null is the pre-selection, all-accounts contract. A selection never auto-adds new accounts.
        public string[]? Accounts { get; init; }
        public DateOnly? From { get; init; }
        public int HistoryDays { get; init; }
    }

    internal bool Enabled => _ring.CanSeal && bool.TryParse(configuration["SimpleFin:Enabled"], out var on) && on;

    private async Task<List<Guid>> OwnersAsync(CancellationToken ct)
    {
        var users = await directory.ListIdentitiesAsync(tenant.TenantId, ct);
        return users.Select(u => u.UserId).ToList();
    }

    private async Task<(ProviderConnectionRecord Row, Dictionary<Guid, Bridge> Links)> LoadAsync(CancellationToken ct)
    {
        var id = tenant.TenantId;
        var row = await db.ProviderConnections.SingleOrDefaultAsync(c => c.ProviderName == ConnectorIds.SimpleFin, ct)
            ?? ProviderConnectionRecord.Create(id, ConnectorIds.SimpleFin, "simplefin", "SimpleFIN Bridge", "Connected", clock.GetUtcNow());
        var stored = db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue;
        if (stored is not null)
        {
            var json = SecretBox.Open(stored, _ring, SecretBox.Aad(id, Purpose, row.Id))
                ?? throw new InvalidOperationException("Unable to open stored SimpleFIN credentials.");
            return (row, JsonSerializer.Deserialize<Dictionary<Guid, Bridge>>(json)
                ?? throw new InvalidOperationException("Invalid stored SimpleFIN credentials."));
        }

        var links = new Dictionary<Guid, Bridge>();
        // Only the legacy household was allowed to use the operator credential. Never infer
        // ownership from stale provider rows in another tenant or from a new signup.
        if (id == TenancySettings.Legacy(configuration).LegacyTenantId &&
            configuration["SimpleFin:AccessUrl"] is { } legacy && !string.IsNullOrWhiteSpace(legacy))
        {
            var users = await OwnersAsync(ct);
            if (users.Count > 1)
            {
                WarnShared(logger, users.Count);
            }

            foreach (var user in users.DefaultIfEmpty(id))
            {
                links[user] = new Bridge { NamespaceId = Guid.Empty, Url = legacy };
            }

            await SaveAsync(row, links, ct);
        }

        return (row, links);
    }

    private async Task SaveAsync(ProviderConnectionRecord row, Dictionary<Guid, Bridge> links, CancellationToken ct)
    {
        if (db.Entry(row).State == EntityState.Detached)
        {
            db.ProviderConnections.Add(row);
        }

        db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
            SecretBox.SealV2(JsonSerializer.Serialize(links), _ring, SecretBox.Aad(tenant.TenantId, Purpose, row.Id));
        await db.SaveChangesAsync(ct);
    }

    internal async Task<IReadOnlyList<Bridge>> ReadAsync(CancellationToken ct)
    {
        var (_, links) = await LoadAsync(ct);
        if (links.Count == 0)
        {
            return [];
        }

        var owners = await OwnersAsync(ct);
        return links.Where(pair => pair.Key == tenant.TenantId || owners.Contains(pair.Key))
            .Select(pair => pair.Value).DistinctBy(b => b.Url, StringComparer.Ordinal).ToList();
    }

    internal string ProtectPreview(string url, Guid id) =>
        SecretBox.SealV2(url, _ring, SecretBox.Aad(tenant.TenantId, "bridge-preview", id));

    internal string? OpenPreview(string sealedUrl, Guid id) =>
        SecretBox.Open(sealedUrl, _ring, SecretBox.Aad(tenant.TenantId, "bridge-preview", id));

    internal async Task<bool> CanConnectAsync(Guid? login, CancellationToken ct)
    {
        var owners = await OwnersAsync(ct);
        return login.HasValue ? owners.Contains(login.Value) :
            owners.Count == 0 && tenant.TenantId == TenancySettings.Legacy(configuration).LegacyTenantId;
    }

    internal async Task<string?> PersonalUrlAsync(Guid login, CancellationToken ct)
    {
        if (!Enabled || !(await OwnersAsync(ct)).Contains(login))
        {
            return null;
        }

        var (_, links) = await LoadAsync(ct);
        // An adopted operator credential is never portable, even if only one owner remains.
        return links.TryGetValue(login, out var link) && link.NamespaceId != Guid.Empty
            && links.Values.Count(b => b.Url == link.Url) == 1 ? link.Url : null;
    }

    private sealed class Destination(Guid id) : ITenantContext
    {
        public Guid TenantId => id;
        public Guid UserId => id;
    }

    internal async Task<bool> ShareAsync(Guid target, Guid login, string url, string[] accounts, DateOnly from,
        IServiceProvider services, CancellationToken ct)
    {
        if (await PersonalUrlAsync(login, ct) != url)
        {
            return false;
        }

        var destination = new Destination(target);
        await using var context = await services.GetRequiredService<Sharding.LedgerShards>().ForTenantAsync(services, destination, ct);
        var store = new SimpleFinBridgeStore(context, directory, destination, configuration, clock, logger);
        return await store.SaveSelectionAsync(login, url, accounts, from, ct);
    }

    internal async Task<bool> SaveSelectionAsync(Guid login, string url, string[] accounts, DateOnly from, CancellationToken ct)
    {
        var (row, links) = await LoadAsync(ct);
        if (links.Any(pair => pair.Key != login && pair.Value.Url == url))
        {
            return false;
        }

        var ns = links.TryGetValue(login, out var previous) && previous.Url == url ? previous.NamespaceId : Guid.NewGuid();
        links[login] = new Bridge
        {
            NamespaceId = ns,
            Url = url,
            Accounts = accounts,
            From = from,
            HistoryDays = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).DayNumber - from.DayNumber + 1,
        };
        await SaveAsync(row, links, ct);
        return true;
    }

    internal async Task<bool> ConnectAsync(Guid? login, string input, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var owner = login ?? tenant.TenantId;
        if (!await CanConnectAsync(login, ct))
        {
            return false;
        }

        var (row, links) = await LoadAsync(ct);
        var url = await SimpleFinCredentials.ResolveAsync(input, ct);
        if (url is null)
        {
            return false;
        }

        var existing = links.Values.FirstOrDefault(b => b.Url == url);
        var ns = links.TryGetValue(owner, out var previous) &&
            links.Values.Count(b => b.NamespaceId == previous.NamespaceId) == 1
            ? previous.NamespaceId : Guid.NewGuid();
        links[owner] = existing ?? new Bridge { NamespaceId = ns, Url = url };
        await SaveAsync(row, links, ct);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Migrating one legacy SimpleFIN Bridge shared by {Count} household logins. Review ownership and replace shared credentials individually.")]
    private static partial void WarnShared(ILogger logger, int count);
}
