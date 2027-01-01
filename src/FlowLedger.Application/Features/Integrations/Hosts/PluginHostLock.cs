using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Application.Features.Integrations.Hosts;

/// <summary>
/// Mutual exclusion per <c>(pluginId, normalised host)</c> between an operator decision (decide, then mark every connection to the host) and a
/// connection saving itself after an authenticated ping (re-read the decision, then write the row). Holding it on both sides makes the operator's
/// decision win deterministically: either the mark runs after the save and finds the row, or the save runs after the decision and sees it. It is
/// never held across an outbound call. With the tenant directory on it is a Postgres advisory lock on the directory database (both sides talk to
/// it, across processes); without the directory there is no decision store, so nothing can be revoked and <see cref="NoPluginHostLock"/> is used.
/// </summary>
internal interface IPluginHostLock
{
    /// <summary>Waits for the lock and holds it until the returned handle is disposed.</summary>
    Task<IAsyncDisposable> AcquireAsync(string pluginId, string normalizedHost, CancellationToken ct);
}

/// <summary>No decision store, so no decision to race with: nothing to hold.</summary>
internal sealed class NoPluginHostLock : IPluginHostLock
{
    public static readonly NoPluginHostLock Instance = new();

    public Task<IAsyncDisposable> AcquireAsync(string pluginId, string normalizedHost, CancellationToken ct) => Task.FromResult<IAsyncDisposable>(Released.Instance);

    private sealed class Released : IAsyncDisposable
    {
        public static readonly Released Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>The operator's decision on a host, with the connection marking that follows it, as one step under the host's lock.</summary>
internal static class PluginHostDecisions
{
    /// <summary>The lock name both sides derive for a host (one per plugin and normalised origin).</summary>
    public static string LockName(string pluginId, string normalizedHost) => $"flowledger:plugin-host:{pluginId}|{normalizedHost}";

    /// <returns>The number of connections put into "needs attention" (0 for an approval).</returns>
    public static async Task<int> DecideAsync(IIntegrationHostStore store, IPluginHostRevocation revocation, IPluginHostLock locks, PluginDescriptor plugin,
        string normalizedHost, HostStatus status, string? reason, CancellationToken ct)
    {
        await using (await locks.AcquireAsync(plugin.Id, normalizedHost, ct))
        {
            await store.DecideAsync(plugin.Id, normalizedHost, status, reason, ct);

            // Anything but an approval disconnects the tenants already using the host (data kept) and raises their connection alert.
            return status == HostStatus.Approved ? 0 : await revocation.MarkRevokedAsync(plugin, normalizedHost, ct);
        }
    }
}
