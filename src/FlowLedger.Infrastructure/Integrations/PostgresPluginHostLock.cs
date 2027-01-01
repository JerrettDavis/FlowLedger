using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Infrastructure.Persistence;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>
/// <see cref="IPluginHostLock"/> as a session-level Postgres advisory lock on one database that every API and worker process shares (the tenant
/// directory, where the host decisions live). Advisory locks are per database, so both sides must name the same connection string; the ledger
/// shards are not used for it. The lock is held on its own connection, so a crashed holder releases it when its session ends.
/// </summary>
internal sealed class PostgresPluginHostLock(string connectionString) : IPluginHostLock
{
    /// <summary>How long a save or a decision waits for the other side (both only hold it for a lookup and a row update).</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public async Task<IAsyncDisposable> AcquireAsync(string pluginId, string normalizedHost, CancellationToken ct) =>
        await PostgresAdvisoryLock.AcquireAsync(connectionString, PluginHostDecisions.LockName(pluginId, normalizedHost), Wait, ct);
}
