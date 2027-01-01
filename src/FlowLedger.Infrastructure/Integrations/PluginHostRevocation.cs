using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>
/// Marks every tenant's stored plugin connection to a host that lost its approval as needing attention (ADR 0018: issue kind
/// <c>Disconnected</c>, user action required, status <c>NeedsAttention</c>). A plugin connection row is found by its provider name prefix
/// (<see cref="PluginDescriptor.ProviderPrefix"/>) and its <c>member_provider_id</c>, which holds the normalised origin the gate approved
/// (plaintext, like QuickBooks' constant tag there; the token stays sealed in <c>bridge_secrets</c>). Nothing is deleted: secrets, links and data are
/// kept so an operator can reverse the decision. The persisted issue is what raises the existing <c>connection_attention</c> alert for the owning
/// tenant (<c>HomeAssistantService</c> reads it). The update spans tenants, so it runs on explicitly unscoped contexts (one per shard when sharded), the
/// same path the webhook tenant lookup uses; the request's tenant-filtered context is never widened.
/// </summary>
internal sealed class EfPluginHostRevocation(Func<IReadOnlyList<FlowLedgerDbContext>> contexts, TimeProvider clock) : IPluginHostRevocation
{
    public const string Status = "NeedsAttention";
    public const string IssueKind = "Disconnected";
    public const string ProviderCode = "host_not_approved";

    public async Task<int> MarkRevokedAsync(PluginDescriptor plugin, string normalizedHost, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var prefix = plugin.ProviderPrefix;
        var message = Message(plugin, normalizedHost);
        var marked = 0;
        foreach (var db in contexts())
        {
            await using (db)
            {
                marked += await db.ProviderConnections
                    .Where(c => c.ProviderName.StartsWith(prefix) && c.MemberProviderId == normalizedHost)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Status, Status)
                        .SetProperty(c => c.IssueKind, IssueKind)
                        .SetProperty(c => c.IssueMessage, message)
                        .SetProperty(c => c.IssueRetryable, false)
                        .SetProperty(c => c.IssueRequiresUserAction, true)
                        .SetProperty(c => c.IssueRetryAfter, (DateTimeOffset?)null)
                        .SetProperty(c => c.IssueAt, now)
                        .SetProperty(c => c.IssueProviderCode, ProviderCode)
                        .SetProperty(c => c.IssueRepairRef, (string?)null)
                        .SetProperty(c => c.IssueInformational, false)
                        .SetProperty(c => c.UpdatedAt, now), ct);
            }
        }

        return marked;
    }

    /// <summary>The issue message for a connection whose host lost its approval (also written by a connection that finds this out itself).</summary>
    internal static string Message(PluginDescriptor plugin, string normalizedHost)
    {
        var message = $"{plugin.DisplayName} can no longer connect to {normalizedHost}: the server is not approved on this installation any more. "
            + "Your data is kept. Connect to an approved server to continue syncing.";
        return message.Length > Sync.EfProviderConnectionStore.MaxMessageLength ? message[..Sync.EfProviderConnectionStore.MaxMessageLength] : message;
    }
}
