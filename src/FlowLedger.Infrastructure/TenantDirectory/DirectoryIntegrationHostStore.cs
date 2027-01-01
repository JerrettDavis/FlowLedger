using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// The hosted-mode plugin host allowlist. Decisions are global per (plugin, host) and live in the directory (<c>directory.integration_hosts</c>),
/// which carries no tenant reference. Which tenants asked lives in the ledger (<c>integration_host_requests</c>), tenant-filtered and under RLS,
/// so a tenant sees only its own requests and the directory cannot be joined to a tenant through this table. Official hosts come from
/// <see cref="PluginDescriptor.OfficialHosts"/>, are never stored and cannot be decided.
/// </summary>
/// <remarks>
/// The two stores share no transaction. A request checks both limits first, then claims the global row (<c>ON CONFLICT DO NOTHING</c>, so two tenants
/// racing for one host get one row), then records the tenant's request; a crash in between leaves a Pending row with no requester, which the
/// operator queue still shows and can reject. Two concurrent requests from one tenant can overshoot a limit by one; the limits are abuse
/// throttles, not quotas.
/// </remarks>
internal sealed class DirectoryIntegrationHostStore(
    DirectoryDb directory,
    FlowLedgerDbContext ledger,
    ITenantContext tenant,
    IPluginRegistry plugins,
    TimeProvider clock) : IIntegrationHostStore
{
    public async Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct)
    {
        if (plugins.Find(pluginId) is not { } plugin || !IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out _))
        {
            return null;
        }

        if (IsOfficial(plugin, normalized!))
        {
            return Official(plugin, normalized!);
        }

        await using var db = directory.Create();
        var row = await db.IntegrationHosts.AsNoTracking().FirstOrDefaultAsync(r => r.PluginId == plugin.Id && r.Host == normalized, ct);
        return row is null ? null : ToDecision(row);
    }

    public async Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct)
    {
        var plugin = plugins.Find(pluginId) ?? throw new PluginValidationException("pluginId", "Unknown plugin.");
        var tenantId = CurrentTenant();
        if (!IntegrationHost.TryNormalize(host, out var normalized, out var error))
        {
            throw new PluginValidationException("baseUrl", error!);
        }

        if (IsOfficial(plugin, normalized!))
        {
            return Official(plugin, normalized!);
        }

        var requests = ledger.Set<IntegrationHostRequest>();
        if (await requests.AnyAsync(r => r.PluginId == plugin.Id && r.Host == normalized, ct))
        {
            return await DecisionAsync(plugin.Id, normalized!, ct);   // already asked: idempotent, not counted again
        }

        // The daily cap counts every new request row; the pending cap only a request that would add a host still awaiting a decision (a new
        // host, or one still pending for someone else). A tenant at the pending cap can still look up a host the operator already decided.
        var now = clock.GetUtcNow();
        var existing = await DecisionAsync(plugin.Id, normalized!, ct);
        await EnforceLimitsAsync(now, countsAsPending: existing.Status == HostStatus.Pending, ct);

        await using (var db = directory.Create())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO directory.integration_hosts (plugin_id, host, status, created_utc)
                VALUES ({plugin.Id}, {normalized}, {DirectoryIntegrationHostRecord.StatusPending}, {now})
                ON CONFLICT (plugin_id, host) DO NOTHING
                """, ct);
        }

        requests.Add(new IntegrationHostRequest { TenantId = tenantId, PluginId = plugin.Id, Host = normalized!, RequestedAt = now });
        try
        {
            await ledger.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            ledger.ChangeTracker.Clear();   // the same tenant's concurrent twin recorded it first
        }

        return await DecisionAsync(plugin.Id, normalized!, ct);
    }

    public async Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct)
    {
        CurrentTenant();
        if (plugins.Find(pluginId) is not { } plugin)
        {
            return [];
        }

        var hosts = await ledger.Set<IntegrationHostRequest>().AsNoTracking()
            .Where(r => r.PluginId == plugin.Id).OrderBy(r => r.RequestedAt).Select(r => r.Host).ToListAsync(ct);
        if (hosts.Count == 0)
        {
            return [];
        }

        await using var db = directory.Create();
        var rows = await db.IntegrationHosts.AsNoTracking().Where(r => r.PluginId == plugin.Id && hosts.Contains(r.Host)).ToDictionaryAsync(r => r.Host, ct);
        return [.. hosts.Select(h => IsOfficial(plugin, h) ? Official(plugin, h)
            : rows.TryGetValue(h, out var row) ? ToDecision(row)
            : new HostDecision(plugin.Id, h, HostStatus.Pending, null, null))];
    }

    public async Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct)
    {
        await using var db = directory.Create();
        var rows = await db.IntegrationHosts.AsNoTracking()
            .Where(r => r.Status == DirectoryIntegrationHostRecord.StatusPending).OrderBy(r => r.CreatedUtc).ToListAsync(ct);
        return [.. rows.Select(ToDecision)];
    }

    public async Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct)
    {
        if (status is not (HostStatus.Approved or HostStatus.Rejected or HostStatus.Revoked))
        {
            throw new ArgumentException("An operator can only approve, reject or revoke a host.", nameof(status));
        }

        var plugin = plugins.Find(pluginId) ?? throw new InvalidOperationException($"Unknown plugin '{pluginId}'.");
        if (!IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out var error))
        {
            throw new PluginValidationException("baseUrl", error!);
        }

        if (IsOfficial(plugin, normalized!))
        {
            throw new InvalidOperationException("An official host is part of the plugin and cannot be approved, rejected or revoked.");
        }

        var now = clock.GetUtcNow();
        var trimmed = Reason(reason);
        await using var db = directory.Create();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO directory.integration_hosts (plugin_id, host, status, reason, created_utc, decided_utc)
            VALUES ({plugin.Id}, {normalized}, {status.ToString()}, {trimmed}, {now}, {now})
            ON CONFLICT (plugin_id, host) DO UPDATE SET status = EXCLUDED.status, reason = EXCLUDED.reason, decided_utc = EXCLUDED.decided_utc
            """, ct);
    }

    public async Task<bool> ApproveIfPendingAsync(string pluginId, string host, string? reason, CancellationToken ct)
    {
        if (plugins.Find(pluginId) is not { } plugin || !IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out _)
            || IsOfficial(plugin, normalized!))
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var trimmed = Reason(reason);
        await using var db = directory.Create();

        // One conditional UPDATE: a decision the operator made since the request (reject, revoke, approve) is never overwritten.
        return await db.IntegrationHosts
            .Where(r => r.PluginId == plugin.Id && r.Host == normalized && r.Status == DirectoryIntegrationHostRecord.StatusPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, nameof(HostStatus.Approved))
                .SetProperty(r => r.Reason, trimmed)
                .SetProperty(r => r.DecidedUtc, now), ct) > 0;
    }

    public async Task RecordProbeAsync(string pluginId, string host, HostProbeResult probe, CancellationToken ct)
    {
        if (plugins.Find(pluginId) is not { } plugin || !IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out _)
            || IsOfficial(plugin, normalized!))
        {
            return;
        }

        var json = JsonSerializer.Serialize(probe with { Detail = probe.Detail is { Length: > 300 } d ? d[..300] : probe.Detail });
        var now = clock.GetUtcNow();
        await using var db = directory.Create();
        await db.IntegrationHosts.Where(r => r.PluginId == plugin.Id && r.Host == normalized)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LastProbe, json).SetProperty(r => r.ProbedUtc, now)
                .SetProperty(r => r.ProbeClaimedUtc, (DateTimeOffset?)null), ct);
    }

    public async Task<DateTimeOffset?> TryClaimProbeAsync(string pluginId, string host, TimeSpan cooldown, TimeSpan lease, CancellationToken ct)
    {
        if (plugins.Find(pluginId) is not { } plugin || !IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out _)
            || IsOfficial(plugin, normalized!))
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var probedBefore = now - cooldown;
        var claimedBefore = now - lease;
        await using var db = directory.Create();

        // One conditional UPDATE: of any number of simultaneous submitters (in any process), exactly one matches the row and wins.
        var won = await db.IntegrationHosts
            .Where(r => r.PluginId == plugin.Id && r.Host == normalized && r.Status == DirectoryIntegrationHostRecord.StatusPending
                && (r.ProbedUtc == null || r.ProbedUtc <= probedBefore)
                && (r.ProbeClaimedUtc == null || r.ProbeClaimedUtc <= claimedBefore))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ProbeClaimedUtc, now), ct) > 0;
        return won ? now : null;
    }

    public async Task ReleaseProbeAsync(string pluginId, string host, DateTimeOffset claim, CancellationToken ct)
    {
        if (plugins.Find(pluginId) is not { } plugin || !IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var normalized, out _))
        {
            return;
        }

        await using var db = directory.Create();
        await db.IntegrationHosts.Where(r => r.PluginId == plugin.Id && r.Host == normalized && r.ProbeClaimedUtc == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ProbeClaimedUtc, (DateTimeOffset?)null), ct);
    }

    /// <summary>
    /// Both limits count the current tenant's request rows only (the ledger filter scopes them): those whose global decision is still Pending,
    /// and those made in the last 24 hours. The daily cap applies to every new request row; the pending cap only when
    /// <paramref name="countsAsPending"/> (the requested host has no decision yet).
    /// </summary>
    private async Task EnforceLimitsAsync(DateTimeOffset now, bool countsAsPending, CancellationToken ct)
    {
        var requests = ledger.Set<IntegrationHostRequest>().AsNoTracking();
        var since = now.AddDays(-1);
        if (await requests.CountAsync(r => r.RequestedAt > since, ct) >= IntegrationHostLimits.MaxRequestsPerTenantPerDay)
        {
            throw new PluginValidationException("baseUrl",
                $"You can submit at most {IntegrationHostLimits.MaxRequestsPerTenantPerDay} hosts for validation per day. Try again tomorrow.");
        }

        if (!countsAsPending)
        {
            return;
        }

        var mine = await requests.Select(r => new { r.PluginId, r.Host }).ToListAsync(ct);
        if (mine.Count < IntegrationHostLimits.MaxPendingPerTenant)
        {
            return;
        }

        var hosts = mine.Select(r => r.Host).Distinct().ToList();
        await using var db = directory.Create();
        var pending = await db.IntegrationHosts.AsNoTracking()
            .Where(r => r.Status == DirectoryIntegrationHostRecord.StatusPending && hosts.Contains(r.Host))
            .Select(r => new { r.PluginId, r.Host }).ToListAsync(ct);
        if (pending.Count(p => mine.Contains(p)) >= IntegrationHostLimits.MaxPendingPerTenant)
        {
            throw new PluginValidationException("baseUrl",
                $"You already have {IntegrationHostLimits.MaxPendingPerTenant} hosts waiting for validation. Wait for a decision before submitting another.");
        }
    }

    private async Task<HostDecision> DecisionAsync(string pluginId, string host, CancellationToken ct)
    {
        await using var db = directory.Create();
        var row = await db.IntegrationHosts.AsNoTracking().FirstOrDefaultAsync(r => r.PluginId == pluginId && r.Host == host, ct);
        return row is null ? new HostDecision(pluginId, host, HostStatus.Pending, null, null) : ToDecision(row);
    }

    /// <summary>Requests are always the current tenant's; a context without one (operator, background) must not record or list them.</summary>
    private Guid CurrentTenant() =>
        tenant is UnscopedTenantContext || tenant.TenantId == Guid.Empty
            ? throw new InvalidOperationException("Host requests need a tenant context.")
            : tenant.TenantId;

    /// <summary>A stored decision reason: trimmed, empty as null, at most 500 characters.</summary>
    private static string? Reason(string? reason)
    {
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        return trimmed is { Length: > 500 } ? trimmed[..500] : trimmed;
    }

    private static bool IsOfficial(PluginDescriptor plugin, string normalized) =>
        plugin.OfficialHosts.Any(o => IntegrationHost.TryNormalize(o, allowNonDefaultPorts: true, out var official, out _)
            && string.Equals(official, normalized, StringComparison.Ordinal));

    private static HostDecision Official(PluginDescriptor plugin, string host) => new(plugin.Id, host, HostStatus.Official, null, null);

    private HostDecision ToDecision(DirectoryIntegrationHostRecord row) =>
        new(row.PluginId, row.Host, Enum.TryParse<HostStatus>(row.Status, out var s) && s != HostStatus.Official ? s : HostStatus.Pending, row.Reason, row.DecidedUtc,
            ReadProbe(row.LastProbe), row.ProbedUtc)
        {
            ProbeInProgress = row.ProbeClaimedUtc is { } claimed && claimed > clock.GetUtcNow() - IntegrationHostLimits.ProbeLease,
        };

    private static HostProbeResult? ReadProbe(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HostProbeResult>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
