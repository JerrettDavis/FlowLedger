using System.Collections.Concurrent;
using System.Security.Cryptography;
using FlowLedger.Application.Features.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Billing state in the directory store (ADR 0024 B2): the Stripe customer mapping, subscriptions, paid periods (the licence the B1
/// evaluator reads) and the idempotent webhook log. Nothing here touches the ledger. A webhook is attributed to a tenant ONLY through the
/// customer mapping; the event payload (metadata, client reference) is never consulted for that.
/// </summary>
internal sealed class DirectoryBillingStore(
    DirectoryDb directory,
    DirectoryTenantRefResolver tenants,
    TimeProvider clock,
    ILogger<DirectoryBillingStore> logger) : IBillingStore, ILicenceStore
{
    private static readonly TimeSpan LicenceCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly string[] ActiveStatuses = ["active", "trialing", "past_due"];

    private readonly ConcurrentDictionary<Guid, (DateTimeOffset Expires, LicenceRecord? Licence)> _licences = new();

    public async Task<string?> FindCustomerAsync(Guid tenant, CancellationToken ct)
    {
        if (await tenants.ResolveAsync(tenant, ct) is not { } tenantRef)
        {
            return null;
        }

        await using var db = directory.Create();
        return await db.BillingCustomers.AsNoTracking().Where(c => c.TenantRef == tenantRef).Select(c => c.StripeCustomerId).FirstOrDefaultAsync(ct);
    }

    public async Task<string> CustomerIdempotencyKeyAsync(Guid tenant, CancellationToken ct)
    {
        var tenantRef = await tenants.ResolveAsync(tenant, ct) ?? throw new BillingTenantUnknownException();
        return "flc-" + Convert.ToHexStringLower(SHA256.HashData(tenantRef.ToByteArray()));
    }

    public async Task<string> SaveCustomerAsync(Guid tenant, string customerId, CancellationToken ct)
    {
        var tenantRef = await tenants.ResolveAsync(tenant, ct) ?? throw new BillingTenantUnknownException();
        await using var db = directory.Create();
        var now = clock.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO directory.billing_customers (stripe_customer_id, tenant_ref, created_utc)
            VALUES ({customerId}, {tenantRef}, {now})
            ON CONFLICT DO NOTHING
            """, ct);
        return await db.BillingCustomers.AsNoTracking().Where(c => c.TenantRef == tenantRef).Select(c => c.StripeCustomerId).SingleAsync(ct);
    }

    public async Task<bool> HasActiveSubscriptionAsync(Guid tenant, CancellationToken ct)
    {
        if (await tenants.ResolveAsync(tenant, ct) is not { } tenantRef)
        {
            return false;
        }

        await using var db = directory.Create();
        return await db.Subscriptions.AsNoTracking().AnyAsync(s => s.TenantRef == tenantRef && s.EndedUtc == null && ActiveStatuses.Contains(s.Status), ct);
    }

    /// <summary>Ids of the tenant's subscriptions the processor is still billing (account deletion cancels these).</summary>
    public async Task<IReadOnlyList<string>> BillingSubscriptionIdsAsync(Guid tenant, CancellationToken ct)
    {
        if (await tenants.ResolveAsync(tenant, ct) is not { } tenantRef)
        {
            return [];
        }

        await using var db = directory.Create();
        return await db.Subscriptions.AsNoTracking()
            .Where(s => s.TenantRef == tenantRef && s.EndedUtc == null && ActiveStatuses.Contains(s.Status))
            .Select(s => s.StripeSubscriptionId).ToListAsync(ct);
    }

    public LicenceRecord? Load(Guid tenant)
    {
        if (tenants.Resolve(tenant) is not { } tenantRef)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        if (_licences.TryGetValue(tenantRef, out var cached) && cached.Expires > now)
        {
            return cached.Licence;
        }

        using var db = directory.Create();
        var periods = db.Licences.AsNoTracking().Where(l => l.TenantRef == tenantRef).OrderBy(l => l.PeriodStart).AsEnumerable()
            .Select(l => new PaidPeriod(l.PeriodStart, l.PeriodEnd)).ToList();
        var subscriptions = db.Subscriptions.AsNoTracking().Where(s => s.TenantRef == tenantRef).ToList();
        var licence = Assemble(periods, subscriptions);
        _licences[tenantRef] = (now + LicenceCacheTtl, licence);
        return licence;
    }

    /// <summary>
    /// Paid periods are the stored invoice periods. Add-ons are those of the subscriptions still billing; once none is, the most recently
    /// updated subscription's add-ons are what the lapsed licence keeps (B1 rule). Connectivity is a "now" entitlement: only a billing subscription has it.
    /// </summary>
    internal static LicenceRecord? Assemble(List<PaidPeriod> periods, List<DirectorySubscriptionRecord> subscriptions)
    {
        if (periods.Count == 0)
        {
            return null;
        }

        var billing = subscriptions.Where(s => s.EndedUtc is null && ActiveStatuses.Contains(s.Status)).ToList();
        var basis = billing.Count > 0 ? billing : [.. subscriptions.OrderByDescending(s => s.UpdatedUtc).Take(1)];
        var addOns = basis.SelectMany(s => s.AddOnIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var packages = basis.SelectMany(s => s.PackageIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new LicenceRecord(periods, addOns, billing.Any(s => s.Connectivity), basis.Any(s => s.HasBasePlan), packages);
    }

    public async Task<BillingApplyOutcome> ApplyAsync(BillingWebhookEvent evt, CancellationToken ct)
    {
        if (evt.Kind == BillingEventKind.Other || string.IsNullOrWhiteSpace(evt.CustomerId))
        {
            return BillingApplyOutcome.Ignored;
        }

        await using var db = directory.Create();
        var tenantRef = await db.BillingCustomers.AsNoTracking()
            .Where(c => c.StripeCustomerId == evt.CustomerId).Select(c => (Guid?)c.TenantRef).FirstOrDefaultAsync(ct);
        if (tenantRef is not { } tenant)
        {
            return BillingApplyOutcome.UnknownCustomer;
        }

        var outcome = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = clock.GetUtcNow();

            // The event id is claimed first. A redelivery (or a concurrent twin, which waits here for the winner to commit) inserts nothing.
            var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO directory.billing_events (event_id, event_type, tenant_ref, outcome, received_utc)
                VALUES ({evt.EventId}, {evt.Type}, {tenant}, {"applied"}, {now})
                ON CONFLICT (event_id) DO NOTHING
                """, ct);
            if (claimed == 0)
            {
                return BillingApplyOutcome.Duplicate;
            }

            var result = await ApplyKindAsync(db, evt, tenant, now, ct);
            await db.SaveChangesAsync(ct);
            if (result == BillingApplyOutcome.Ignored)
            {
                await db.BillingEvents.Where(e => e.EventId == evt.EventId).ExecuteUpdateAsync(s => s.SetProperty(e => e.Outcome, "ignored"), ct);
            }

            await tx.CommitAsync(ct);
            return result;
        });

        if (outcome == BillingApplyOutcome.Applied)
        {
            _licences.TryRemove(tenant, out _);
        }

        return outcome;
    }

    private async Task<BillingApplyOutcome> ApplyKindAsync(DirectoryDbContext db, BillingWebhookEvent evt, Guid tenant, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(evt.SubscriptionId))
        {
            return BillingApplyOutcome.Ignored;
        }

        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.SubscriptionId, ct);
        if (sub is not null && sub.TenantRef != tenant)
        {
            // A subscription id already owned by another tenant: never move it. Only the customer mapping attributes events.
            CrossTenantSubscription(logger, evt.EventId, null);
            return BillingApplyOutcome.Ignored;
        }

        switch (evt.Kind)
        {
            case BillingEventKind.CheckoutCompleted:
                if (sub is not null)
                {
                    return BillingApplyOutcome.Ignored;
                }

                db.Subscriptions.Add(NewSubscription(evt, tenant, now));
                return BillingApplyOutcome.Applied;

            case BillingEventKind.SubscriptionChanged:
                return await ApplySubscriptionAsync(db, sub, evt, tenant, now, ct);

            case BillingEventKind.SubscriptionDeleted:
                sub ??= db.Subscriptions.Add(NewSubscription(evt, tenant, now)).Entity;
                sub.Status = "canceled";
                sub.LastEventCreated = Max(sub.LastEventCreated, evt.Created);
                sub.UpdatedUtc = now;
                await EndAsync(db, sub, evt.EndedAt ?? evt.Created, ct);
                return BillingApplyOutcome.Applied;

            case BillingEventKind.InvoicePaid:
                return await ApplyPaidInvoiceAsync(db, sub, evt, tenant, now, ct);

            case BillingEventKind.InvoicePaymentFailed:
                if (sub is null || sub.EndedUtc is not null || !ActiveStatuses.Contains(sub.Status) || sub.Status == "past_due")
                {
                    return BillingApplyOutcome.Ignored;
                }

                sub.Status = "past_due";
                sub.UpdatedUtc = now;
                return BillingApplyOutcome.Applied;

            default:
                return BillingApplyOutcome.Ignored;
        }
    }

    private static async Task<BillingApplyOutcome> ApplySubscriptionAsync(
        DirectoryDbContext db, DirectorySubscriptionRecord? sub, BillingWebhookEvent evt, Guid tenant, DateTimeOffset now, CancellationToken ct)
    {
        if (sub is null)
        {
            sub = db.Subscriptions.Add(NewSubscription(evt, tenant, now)).Entity;
        }
        else if (evt.Created < sub.LastEventCreated)
        {
            return BillingApplyOutcome.Ignored;   // a stale delivery must not overwrite newer state
        }

        sub.Status = string.IsNullOrWhiteSpace(evt.Status) ? sub.Status : evt.Status;
        sub.AddOnIds = [.. evt.AddOnIds];
        sub.Connectivity = evt.HasConnectivity;
        sub.HasBasePlan = evt.HasBasePlan;
        sub.PackageIds = [.. evt.PackageIds];
        sub.PeriodStart = evt.PeriodStart ?? sub.PeriodStart;
        sub.PeriodEnd = evt.PeriodEnd ?? sub.PeriodEnd;
        sub.LastEventCreated = evt.Created;
        sub.UpdatedUtc = now;
        if (sub.Status is "canceled" or "incomplete_expired")
        {
            await EndAsync(db, sub, evt.EndedAt ?? evt.Created, ct);
        }

        return BillingApplyOutcome.Applied;
    }

    private static async Task<BillingApplyOutcome> ApplyPaidInvoiceAsync(
        DirectoryDbContext db, DirectorySubscriptionRecord? sub, BillingWebhookEvent evt, Guid tenant, DateTimeOffset now, CancellationToken ct)
    {
        if (evt.PeriodStart is not { } start || evt.PeriodEnd is not { } end)
        {
            return BillingApplyOutcome.Ignored;
        }

        if (sub?.EndedUtc is { } ended && ended < end)
        {
            end = ended;   // a late invoice cannot extend a subscription that has already ended
        }

        if (end <= start)
        {
            return BillingApplyOutcome.Ignored;
        }

        var existing = await db.Licences.FirstOrDefaultAsync(l => l.TenantRef == tenant && l.StripeSubscriptionId == evt.SubscriptionId && l.PeriodStart == start, ct);
        if (existing is null)
        {
            db.Licences.Add(new DirectoryLicenceRecord
            {
                Id = Guid.NewGuid(),
                TenantRef = tenant,
                StripeSubscriptionId = evt.SubscriptionId!,
                PeriodStart = start,
                PeriodEnd = end,
                SourceEventId = evt.EventId,
                CreatedUtc = now,
            });
        }
        else if (existing.PeriodEnd == end)
        {
            return BillingApplyOutcome.Ignored;
        }
        else
        {
            existing.PeriodEnd = end;
            existing.SourceEventId = evt.EventId;
        }

        return BillingApplyOutcome.Applied;
    }

    /// <summary>The subscription ended at <paramref name="endedAt"/>: stop paid time there (an immediate cancel can cut a period short).</summary>
    private static async Task EndAsync(DirectoryDbContext db, DirectorySubscriptionRecord sub, DateTimeOffset endedAt, CancellationToken ct)
    {
        sub.EndedUtc ??= endedAt;
        var ended = sub.EndedUtc.Value;
        var periods = await db.Licences.Where(l => l.TenantRef == sub.TenantRef && l.StripeSubscriptionId == sub.StripeSubscriptionId && l.PeriodEnd > ended).ToListAsync(ct);
        foreach (var period in periods)
        {
            if (period.PeriodStart >= ended)
            {
                db.Licences.Remove(period);
            }
            else
            {
                period.PeriodEnd = ended;
            }
        }
    }

    private static DirectorySubscriptionRecord NewSubscription(BillingWebhookEvent evt, Guid tenant, DateTimeOffset now) => new()
    {
        StripeSubscriptionId = evt.SubscriptionId!,
        TenantRef = tenant,
        StripeCustomerId = evt.CustomerId!,
        Status = evt.Kind == BillingEventKind.SubscriptionDeleted ? "canceled" : evt.Status ?? "incomplete",
        AddOnIds = [.. evt.AddOnIds],
        Connectivity = evt.HasConnectivity,
        HasBasePlan = evt.HasBasePlan,
        PackageIds = [.. evt.PackageIds],
        PeriodStart = evt.PeriodStart,
        PeriodEnd = evt.PeriodEnd,
        LastEventCreated = evt.Created,
        UpdatedUtc = now,
    };

    private static readonly Action<ILogger, string, Exception?> CrossTenantSubscription = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(1, nameof(CrossTenantSubscription)), "Billing event {EventId} names a subscription owned by a different tenant; ignored.");

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
