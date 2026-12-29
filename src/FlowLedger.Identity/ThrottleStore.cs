using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Identity;

/// <summary>One counter an acquire must stay under: an opaque (already hashed) key and the most hits allowed in the window.</summary>
internal readonly record struct ThrottleBudget(string Key, int Limit);

/// <summary>
/// Where the sliding-window hit counts live (<c>Signup:Throttle:Store</c>). <see cref="TryAcquireAsync"/> is all-or-nothing: when any budget is already
/// full nothing is counted, otherwise one hit is recorded against every budget.
/// </summary>
internal interface IThrottleStore
{
    Task<bool> TryAcquireAsync(IReadOnlyList<ThrottleBudget> budgets, TimeSpan window, CancellationToken ct = default);
}

/// <summary>Values of <c>Signup:Throttle:Store</c>.</summary>
internal static class ThrottleStores
{
    public const string Memory = "Memory";
    public const string Database = "Database";

    public static bool IsDatabase(string? value) => string.Equals(value?.Trim(), Database, StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), Memory, StringComparison.OrdinalIgnoreCase) || IsDatabase(value);
}

/// <summary>Default store: counts live in this process only (so N instances allow N times the limit, and a restart forgets them).</summary>
internal sealed partial class InMemoryThrottleStore(TimeProvider clock, ILogger<InMemoryThrottleStore> logger) : IThrottleStore
{
    private const int MaxKeys = 100_000;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private DateTimeOffset _nextSweep;

    public Task<bool> TryAcquireAsync(IReadOnlyList<ThrottleBudget> budgets, TimeSpan window, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (now >= _nextSweep)
            {
                foreach (var key in _hits.Keys.ToList())
                {
                    _ = Count(key, now, window);
                }

                _nextSweep = now + SweepEvery;
            }

            if (budgets.Any(b => Count(b.Key, now, window) >= b.Limit))
            {
                return Task.FromResult(false);
            }

            if (budgets.Count > 0 && _hits.Count >= MaxKeys)
            {
                LogSaturated(logger);
                return Task.FromResult(false); // fail closed: better to withhold a mail than to let a flood of fresh addresses through
            }

            foreach (var budget in budgets)
            {
                if (!_hits.TryGetValue(budget.Key, out var queue))
                {
                    _hits[budget.Key] = queue = new Queue<DateTimeOffset>();
                }

                queue.Enqueue(now);
            }

            return Task.FromResult(true);
        }
    }

    private int Count(string key, DateTimeOffset now, TimeSpan window)
    {
        if (!_hits.TryGetValue(key, out var queue))
        {
            return 0;
        }

        while (queue.Count > 0 && now - queue.Peek() >= window)
        {
            queue.Dequeue();
        }

        if (queue.Count == 0)
        {
            _hits.Remove(key);
        }

        return queue.Count;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The account email throttle table is full; withholding emails until entries expire.")]
    private static partial void LogSaturated(ILogger logger);
}

/// <summary>One recorded hit in <c>identity.signup_throttle_hits</c>. The key is a SHA-256 hash, so neither addresses nor IPs are stored.</summary>
internal sealed class ThrottleHit
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Shared store: hits are rows in the identity database, so every instance counts against the same limit and a restart forgets nothing. On Postgres the
/// check-and-record runs in one transaction holding a per-key advisory lock, so two instances cannot both take the last slot. Any database failure fails
/// closed (the email is withheld and the visitor still sees the normal answer).
/// </summary>
internal sealed partial class DatabaseThrottleStore(IServiceScopeFactory scopes, TimeProvider clock, ILogger<DatabaseThrottleStore> logger) : IThrottleStore
{
    private const int SweepBatch = 500;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(5);

    private long _nextSweepTicks;

    public async Task<bool> TryAcquireAsync(IReadOnlyList<ThrottleBudget> budgets, TimeSpan window, CancellationToken ct = default)
    {
        if (budgets.Count == 0)
        {
            return true;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityStoreDbContext>();
            var now = clock.GetUtcNow();
            var cutoff = now - window;

            await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
            if (tx is not null)
            {
                // Sorted, so two callers touching the same keys always lock them in the same order.
                foreach (var key in budgets.Select(b => b.Key).Order(StringComparer.Ordinal))
                {
                    await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
                }
            }

            foreach (var budget in budgets)
            {
                var used = await db.ThrottleHits.CountAsync(h => h.Key == budget.Key && h.At > cutoff, ct);
                if (used >= budget.Limit)
                {
                    return false;
                }
            }

            foreach (var budget in budgets)
            {
                db.ThrottleHits.Add(new ThrottleHit { Id = Guid.NewGuid(), Key = budget.Key, At = now });
            }

            await SweepAsync(db, now, cutoff, ct);
            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStoreFailed(logger, ex.GetType().Name);
            return false;
        }
    }

    // Expired rows are dropped a small batch at a time, at most every few minutes per instance, inside the caller's transaction.
    private async Task SweepAsync(IdentityStoreDbContext db, DateTimeOffset now, DateTimeOffset cutoff, CancellationToken ct)
    {
        var next = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks < next || Interlocked.CompareExchange(ref _nextSweepTicks, (now + SweepEvery).UtcTicks, next) != next)
        {
            return;
        }

        var expired = await db.ThrottleHits.Where(h => h.At <= cutoff).OrderBy(h => h.At).Take(SweepBatch).ToListAsync(ct);
        db.ThrottleHits.RemoveRange(expired);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The shared account email throttle could not reach the identity database ({ErrorType}); withholding the email.")]
    private static partial void LogStoreFailed(ILogger logger, string errorType);
}
