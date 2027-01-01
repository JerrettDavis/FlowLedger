namespace FlowLedger.Application.Features.Integrations.Hosts;

/// <summary>
/// The hosted-mode host allowlist. A decision is global per <c>(pluginId, host)</c> and applies to every tenant; a request is the current
/// tenant's own and only that tenant sees it. Hosts are normalised with <see cref="IntegrationHost.TryNormalize(string?, out string?, out string?)"/>
/// before any lookup, so callers may pass the URL the user typed.
/// </summary>
internal interface IIntegrationHostStore
{
    /// <summary>The global decision for the host, <see cref="HostStatus.Official"/> for a descriptor host, or null when nobody has asked.</summary>
    Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct);

    /// <summary>Asks for the host on behalf of the current tenant. Idempotent per <c>(pluginId, host)</c>; enforces the per-tenant limits.</summary>
    Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct);

    /// <summary>The current tenant's requests for the plugin, with their global decisions.</summary>
    Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct);

    /// <summary>Operator queue: every host still awaiting a decision, across plugins.</summary>
    Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct);

    /// <summary>Operator decision. Throws <see cref="InvalidOperationException"/> for an official host.</summary>
    Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct);

    /// <summary>
    /// Automatic approval: moves the host to <see cref="HostStatus.Approved"/> only if its row is still <see cref="HostStatus.Pending"/>, in one atomic
    /// step, so a rejection or revocation the operator made meanwhile is never overwritten. False when nothing changed (decided already, no row,
    /// official or not a valid host).
    /// </summary>
    Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct);

    /// <summary>Stores the latest automated check of a host that has a row (no-op for official or unknown hosts), ending any probe claim. Global, like the decision.</summary>
    Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct);

    /// <summary>
    /// Claims the right to probe a still-pending host, in one atomic step across API processes: only when no probe was recorded within
    /// <paramref name="cooldown"/> and no other claim younger than <paramref name="lease"/> is held. Returns the claim (pass it to
    /// <see cref="ReleaseProbeAsync"/> if the probe fails), or null when another submitter probes or probed recently, or the host is not pending.
    /// </summary>
    Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct);

    /// <summary>Gives up a claim whose probe failed before a result was recorded; a newer claim is never cleared.</summary>
    Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct);
}

/// <summary>Abuse limits on host requests (spec: cap pending requests per tenant and per day).</summary>
internal static class IntegrationHostLimits
{
    public const int MaxPendingPerTenant = 5;
    public const int MaxRequestsPerTenantPerDay = 10;

    /// <summary>How long a probe claim holds before another submitter may take it over (well above the 20 s plugin HTTP timeout).</summary>
    public static readonly TimeSpan ProbeLease = TimeSpan.FromMinutes(2);
}
