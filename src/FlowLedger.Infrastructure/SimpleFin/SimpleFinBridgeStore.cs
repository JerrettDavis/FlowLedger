using System.Text.Json;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.SimpleFin;

internal sealed partial class SimpleFinBridgeStore(
    FlowLedgerDbContext db, HostDb host, ITenantContext tenant, IConfiguration configuration,
    TimeProvider clock, ILogger<SimpleFinBridgeStore> logger)
{
    internal const string Purpose = "simplefin-bridges";
    private readonly SecretKeyRing _ring = DependencyInjection.SecretsKeyRing(configuration,
        "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey");

    internal sealed class Bridge
    {
        public required Guid NamespaceId { get; init; }
        public required string Url { get; init; }
    }

    internal bool Enabled => _ring.CanSeal && bool.TryParse(configuration["SimpleFin:Enabled"], out var on) && on;

    private async Task<List<Guid>> OwnersAsync(CancellationToken ct)
    {
        await using var directory = host.Create();
        return await directory.AppUsers.Where(u => u.HomeTenantId == tenant.TenantId)
            .OrderBy(u => u.CreatedUtc).Select(u => u.Id).ToListAsync(ct);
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

    internal async Task<bool> ConnectAsync(Guid? login, string input, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var owners = await OwnersAsync(ct);
        var owner = login ?? tenant.TenantId;
        if (login.HasValue ? !owners.Contains(owner) : owners.Count != 0 ||
            tenant.TenantId != TenancySettings.Legacy(configuration).LegacyTenantId)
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
