using System.Collections.Concurrent;
using FlowLedger.Application.Features.Billing;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Connectivity metering and the operator margin data in the directory store (ADR 0024 B3). Recording is an idempotent
/// <c>INSERT ... ON CONFLICT DO NOTHING</c> keyed by (tenant_ref, provider, month), fronted by a per-process memo so a busy tenant costs one
/// write per provider per month. Nothing here touches the ledger and nothing stored identifies a person.
/// </summary>
internal sealed class DirectoryUsageStore(DirectoryDb directory, DirectoryTenantRefResolver tenants, TimeProvider clock) : IUsageMeter, IMarginDataSource
{
    private readonly ConcurrentDictionary<(Guid TenantRef, string Provider, DateOnly Month), byte> _recorded = new();

    public async Task RecordActiveAsync(Guid tenant, string provider, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (await tenants.ResolveAsync(tenant, ct) is not { } tenantRef)
        {
            return;   // not in the directory: nothing to attribute the usage to
        }

        var utc = at.ToUniversalTime();
        var month = new DateOnly(utc.Year, utc.Month, 1);
        var key = (tenantRef, provider.ToLowerInvariant(), month);
        if (_recorded.ContainsKey(key))
        {
            return;
        }

        await using var db = directory.Create();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO directory.usage_snapshots (tenant_ref, provider, month, first_active_utc)
            VALUES ({tenantRef}, {key.Item2}, {month}, {clock.GetUtcNow()})
            ON CONFLICT (tenant_ref, provider, month) DO NOTHING
            """, ct);
        _recorded[key] = 0;   // memoised only after the write succeeded, so a failure is retried by the next sync
    }

    public async Task<IReadOnlyList<ProviderMonthUsage>> ReadUsageAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await LoadAsync(from, to, ct);
        return [.. rows.GroupBy(r => (r.Month, r.Provider)).Select(g => new ProviderMonthUsage(g.Key.Month, g.Key.Provider, g.Select(r => r.TenantRef).Distinct().Count()))];
    }

    public async Task<IReadOnlyDictionary<DateOnly, int>> ReadActiveTenantsAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await LoadAsync(from, to, ct);
        return rows.GroupBy(r => r.Month).ToDictionary(g => g.Key, g => g.Select(r => r.TenantRef).Distinct().Count());
    }

    public async Task<IReadOnlyList<PaidTenantPeriod>> ReadPaidPeriodsAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var start = new DateTimeOffset(from.Year, from.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(to.Year, to.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        await using var db = directory.Create();
        var periods = await db.Licences.AsNoTracking().Where(l => l.PeriodStart < end && l.PeriodEnd > start)
            .Select(l => new { l.TenantRef, l.PeriodStart, l.PeriodEnd }).ToListAsync(ct);
        var subscriptions = await db.Subscriptions.AsNoTracking().Select(s => new { s.TenantRef, s.AddOnIds, s.PackageIds, s.HasBasePlan }).ToListAsync(ct);
        var addOns = subscriptions.GroupBy(s => s.TenantRef)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<string>)[.. g.SelectMany(s => s.AddOnIds).Distinct(StringComparer.OrdinalIgnoreCase)]);
        var packages = subscriptions.GroupBy(s => s.TenantRef)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<string>)[.. g.SelectMany(s => s.PackageIds).Distinct(StringComparer.OrdinalIgnoreCase)]);
        var withBase = subscriptions.Where(s => s.HasBasePlan).Select(s => s.TenantRef).ToHashSet();
        return [.. periods.Select(p => new PaidTenantPeriod(p.TenantRef, p.PeriodStart, p.PeriodEnd, addOns.GetValueOrDefault(p.TenantRef) ?? [])
        {
            PackageIds = packages.GetValueOrDefault(p.TenantRef) ?? [],
            HasBasePlan = withBase.Contains(p.TenantRef) || !addOns.ContainsKey(p.TenantRef),
        })];
    }

    private async Task<List<DirectoryUsageSnapshotRecord>> LoadAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var first = new DateOnly(from.Year, from.Month, 1);
        var last = new DateOnly(to.Year, to.Month, 1);
        await using var db = directory.Create();
        return await db.UsageSnapshots.AsNoTracking().Where(u => u.Month >= first && u.Month <= last).ToListAsync(ct);
    }
}
