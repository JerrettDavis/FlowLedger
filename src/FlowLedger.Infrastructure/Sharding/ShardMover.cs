using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Sharding;

/// <summary>Why a tenant move was not started (nothing was changed).</summary>
internal sealed class ShardMoveRefusedException(string message) : InvalidOperationException(message);

/// <summary>Raised by a test hook to simulate a crash between phases; the directory state is left exactly as a crash would leave it.</summary>
internal sealed class ShardMoveInterruptedException(string phase) : InvalidOperationException($"Interrupted after '{phase}'.");

/// <summary>Test seams: <see cref="Phase"/> runs after each durable phase (it may throw to simulate a crash), <see cref="AfterCopy"/> runs inside the target transaction before verification.</summary>
internal sealed record ShardMoveHooks(Func<string, Task>? Phase = null, Func<NpgsqlConnection, NpgsqlTransaction, Task>? AfterCopy = null);

internal enum ShardMoveOutcome
{
    DryRun,
    Moved,
    AlreadyOnTarget,
    PurgedStrayCopies,
    AbortedVerifyMismatch,
    AbortedWritesDuringFence,
}

internal sealed record ShardMoveReport(
    ShardMoveOutcome Outcome, Guid LedgerTenant, string Source, string Target, IReadOnlyDictionary<string, long> Rows, int EncryptedValuesVerified, string Detail, bool Resumed);

/// <summary>
/// Moves one tenant's ledger rows from one shard to another (ADR 0023 P5). The protocol, in order:
/// <list type="number">
/// <item>Validate and take two Postgres advisory locks on primary: a per-tenant move lock (no two movers) and the tenant's sync lock (a running sync means writes cannot be fenced: refuse).</item>
/// <item><b>Fence</b>: one atomic UPDATE of <c>directory.shards</c> to the marker <c>moving:source:target</c>. The resolver turns the marker into <see cref="TenantMovingException"/> and never caches it, so every request, job and tool for the tenant fails closed on its next lookup; processes holding a cached assignment are waited out (the resolver TTL plus a margin). The marker is also the durable resume state.</item>
/// <item><b>Copy</b>: the tenant's rows are read from the source in one repeatable-read transaction (counts and hashes describe one instant) and COPY-ed verbatim (CSV, via a temp staging table because COPY FROM is refused under row-level security) into the target in ONE transaction, parents first, after clearing any partial copy there. Ciphertext moves as the stored text; its AAD (tenant id, table, column, row id) does not change, and the verification compares the encrypted values themselves.</item>
/// <item><b>Verify</b> before commit: row count and an order-independent row hash per table, source against target. A mismatch rolls the target back and lifts the fence.</item>
/// <item><b>Re-check the source</b>: its counts and hashes must still equal the snapshot, i.e. nothing wrote through the fence; otherwise roll back, lift the fence, report.</item>
/// <item><b>Commit, flip, purge</b>: commit the target, atomically flip the directory pointer to the target (which lifts the fence), invalidate the local cache, delete the tenant from the source and prove it is empty.</item>
/// </list>
/// A crash is resumable by running the same command again: before the flip the target copy is discarded and redone; after it, stray source rows are verified against the target and purged. Nothing in the source is deleted until the target has been verified, committed and made current.
/// </summary>
internal sealed partial class ShardMover(
    LedgerShards shards, ITenantShardResolver resolver, DirectoryDb directory, ILedgerTenantIdDeriver deriver, IAuditLog? audit, TimeProvider clock, TimeSpan defaultFenceWait)
{
    public static readonly TimeSpan MaxFenceWait = TimeSpan.FromMinutes(10);

    internal static readonly string[] NeverCopy = ["__EFMigrationsHistory"];

    public async Task<ShardMoveReport> MoveAsync(Guid tenantRefOrLedgerId, string target, bool dryRun, TimeSpan? fenceWait, ShardMoveHooks? hooks, CancellationToken ct)
    {
        hooks ??= new ShardMoveHooks();
        if (!shards.Enabled)
        {
            throw new ShardMoveRefusedException("TenantProtection:Sharding is off: there is only one ledger database.");
        }

        if (!shards.Contains(target))
        {
            throw new ShardMoveRefusedException($"Shard '{target}' is not configured (ConnectionStrings:{ShardingSettings.ConnectionPrefix}{target}). Known shards: {string.Join(", ", shards.Names)}.");
        }

        var wait = fenceWait ?? defaultFenceWait;
        if (wait < TimeSpan.Zero || wait > MaxFenceWait)
        {
            throw new ShardMoveRefusedException($"The fence wait must be between 0 and {MaxFenceWait.TotalMinutes:0} minutes: a cached shard assignment that long cannot be waited out, so writes could not be fenced.");
        }

        var (tenantRef, ledger) = await ResolveAsync(tenantRefOrLedgerId, ct);
        var state = await ReadStateAsync(tenantRef, ct);
        var resumed = state.Moving;
        string source;
        if (state.Moving)
        {
            if (!string.Equals(state.Target, target, StringComparison.Ordinal))
            {
                throw new ShardMoveRefusedException($"A move from '{state.Source}' to '{state.Target}' is already in progress for this tenant. Re-run it with target '{state.Target}' to finish it.");
            }

            source = state.Source!;
        }
        else
        {
            source = state.Current;
        }

        if (!shards.Contains(source))
        {
            throw new ShardMoveRefusedException($"The tenant's current shard '{source}' has no connection string here.");
        }

        if (!resumed && string.Equals(source, target, StringComparison.Ordinal))
        {
            return await FinishOnTargetAsync(ledger, target, dryRun, ct);
        }

        // The two shards must run the same schema, or a verbatim copy is meaningless.
        await RequireSameSchemaAsync(source, target, ct);

        if (dryRun)
        {
            var plan = await DescribeAsync(source, ledger, ct);
            var targetRows = await CountRowsAsync(target, ledger, ct);
            var strays = targetRows.Values.Sum();
            return new ShardMoveReport(ShardMoveOutcome.DryRun, ledger, source, target, plan.Counts, 0,
                $"Would fence the tenant, copy {plan.Counts.Values.Sum()} row(s) in {plan.Counts.Count} table(s) to '{target}' (it already holds {strays} row(s) of this tenant, which would be discarded), verify, flip and purge '{source}'. Fence wait {wait.TotalSeconds:0}s.", resumed);
        }

        await using var moveLock = await PostgresAdvisoryLock.TryAcquireAsync(shards.PrimaryConnectionString, "flowledger:shard-move:" + ledger.ToString("N"), ct)
            ?? throw new ShardMoveRefusedException("Another move of this tenant is running.");
        await using var syncLock = await PostgresAdvisoryLock.TryAcquireAsync(shards.PrimaryConnectionString, "flowledger-sync:" + ledger, ct)
            ?? throw new ShardMoveRefusedException("A provider sync for this tenant is running, so its writes cannot be fenced right now. Retry when it has finished.");

        var marker = TenantMovingException.Marker(source, target);
        if (!resumed)
        {
            await FenceAsync(tenantRef, source, marker, ct);
            await RecordAsync("shard.move.fenced", $"tenant={ledger:D} {source}->{target}", ct);
        }

        resolver.Invalidate(ledger);
        await hooks.Phase.InvokeAsync("fenced");

        try
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct); // let every process's cached assignment lapse: from here the tenant resolves to the fence everywhere
            }

            var outcome = await CopyVerifyAsync(source, target, ledger, hooks, ct);
            if (outcome.Aborted is { } aborted)
            {
                await UnfenceAsync(tenantRef, marker, source, ct);
                resolver.Invalidate(ledger);
                await RecordAsync("shard.move.aborted", $"tenant={ledger:D} {source}->{target} reason={aborted.Outcome}", ct);
                return new ShardMoveReport(aborted.Outcome, ledger, source, target, outcome.Counts, outcome.EncryptedValues, aborted.Detail, resumed);
            }

            await hooks.Phase.InvokeAsync("copied");
            await FlipAsync(tenantRef, marker, target, ct);
            resolver.Invalidate(ledger);
            await RecordAsync("shard.move.flipped", $"tenant={ledger:D} {source}->{target} rows={outcome.Counts.Values.Sum()}", ct);
            await hooks.Phase.InvokeAsync("flipped");

            await PurgeAsync(source, ledger, ct);
            var left = (await CountRowsAsync(source, ledger, ct)).Values.Sum();
            if (left != 0)
            {
                throw new InvalidOperationException($"The purge of '{source}' left {left} row(s) of the tenant. The tenant is already served from '{target}'; re-run the command to purge again.");
            }

            await RecordAsync("shard.move.complete", $"tenant={ledger:D} {source}->{target} rows={outcome.Counts.Values.Sum()}", ct);
            return new ShardMoveReport(ShardMoveOutcome.Moved, ledger, source, target, outcome.Counts, outcome.EncryptedValues,
                $"Moved {outcome.Counts.Values.Sum()} row(s); {outcome.EncryptedValues} encrypted value(s) verified byte-identical.", resumed);
        }
        finally
        {
            resolver.Invalidate(ledger);
        }
    }

    // ── state ───────────────────────────────────────────────────────────────

    private sealed record MoveState(string Current, bool Moving, string? Source, string? Target);

    private async Task<(Guid TenantRef, Guid Ledger)> ResolveAsync(Guid given, CancellationToken ct)
    {
        await using var db = directory.Create();
        var record = await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.TenantRef == given, ct)
            ?? await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.LegacyTenantId == given, ct)
            ?? throw new ShardMoveRefusedException($"No tenant {given:D} in the directory.");
        if (LedgerIdentity.InFlight(record))
        {
            throw new ShardMoveRefusedException("A ledger id re-key (or its rollback) is in flight for this tenant (issue #315); finish it before moving the tenant.");
        }

        return (record.TenantRef, LedgerIdentity.Current(record, deriver));
    }

    private async Task<MoveState> ReadStateAsync(Guid tenantRef, CancellationToken ct)
    {
        await using var db = directory.Create();
        var name = await db.Shards.AsNoTracking().Where(s => s.TenantRef == tenantRef).Select(s => s.ShardName).FirstOrDefaultAsync(ct) ?? LedgerShards.Primary;
        if (!TenantMovingException.IsMarker(name))
        {
            return new MoveState(name, false, null, null);
        }

        if (name.StartsWith(TenantMovingException.RekeyPrefix, StringComparison.Ordinal))
        {
            throw new ShardMoveRefusedException("A ledger id re-key (or its rollback) is in flight for this tenant (issue #315); finish it before moving the tenant.");
        }

        var parts = name.Split(':');
        return parts.Length == 3
            ? new MoveState(parts[1], true, parts[1], parts[2])
            : throw new ShardMoveRefusedException($"The directory holds an unreadable move marker '{name}'.");
    }

    private async Task FenceAsync(Guid tenantRef, string source, string marker, CancellationToken ct)
    {
        await using var db = directory.Create();
        var now = clock.GetUtcNow();
        if (!await db.Shards.AnyAsync(x => x.TenantRef == tenantRef, ct))
        {
            // A tenant with no shard row is on primary: record that, so the fence below has a row to flip.
            db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = LedgerShards.Primary, AssignedUtc = now });
            await db.SaveChangesAsync(ct);
        }

        var rows = await db.Shards.Where(x => x.TenantRef == tenantRef && x.ShardName == source)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ShardName, marker).SetProperty(x => x.AssignedUtc, now), ct);
        if (rows != 1)
        {
            throw new ShardMoveRefusedException("The tenant's shard assignment changed while the move was starting. Nothing was changed; retry.");
        }
    }

    private async Task UnfenceAsync(Guid tenantRef, string marker, string source, CancellationToken ct)
    {
        await using var db = directory.Create();
        var now = clock.GetUtcNow();
        await db.Shards.Where(x => x.TenantRef == tenantRef && x.ShardName == marker)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ShardName, source).SetProperty(x => x.AssignedUtc, now), ct);
    }

    private async Task FlipAsync(Guid tenantRef, string marker, string target, CancellationToken ct)
    {
        await using var db = directory.Create();
        var now = clock.GetUtcNow();
        var rows = await db.Shards.Where(x => x.TenantRef == tenantRef && x.ShardName == marker)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ShardName, target).SetProperty(x => x.AssignedUtc, now), ct);
        if (rows != 1)
        {
            throw new InvalidOperationException("The move marker disappeared before the directory pointer could be flipped; not purging the source.");
        }
    }

    // ── already on the target: leftovers from a crash after the flip ─────────

    private async Task<ShardMoveReport> FinishOnTargetAsync(Guid ledger, string target, bool dryRun, CancellationToken ct)
    {
        var strays = new List<string>();
        foreach (var other in shards.Names.Where(n => n != target))
        {
            if ((await CountRowsAsync(other, ledger, ct)).Values.Sum() > 0)
            {
                strays.Add(other);
            }
        }

        if (strays.Count == 0)
        {
            return new ShardMoveReport(ShardMoveOutcome.AlreadyOnTarget, ledger, target, target, new Dictionary<string, long>(), 0, "The tenant is already on that shard and no other shard holds a copy.", false);
        }

        if (dryRun)
        {
            return new ShardMoveReport(ShardMoveOutcome.DryRun, ledger, string.Join(",", strays), target, new Dictionary<string, long>(), 0,
                $"The tenant is on '{target}' but shard(s) {string.Join(", ", strays)} still hold stray copies of its rows (an earlier move stopped before purging). A real run would verify them against '{target}' and purge them.", true);
        }

        await using var moveLock = await PostgresAdvisoryLock.TryAcquireAsync(shards.PrimaryConnectionString, "flowledger:shard-move:" + ledger.ToString("N"), ct)
            ?? throw new ShardMoveRefusedException("Another move of this tenant is running.");
        var purged = 0L;
        foreach (var stray in strays)
        {
            // Only delete a copy that is provably the same data the target now serves.
            var a = await SnapshotAsync(stray, ledger, ct);
            var b = await SnapshotAsync(target, ledger, ct);
            if (!SameSnapshot(a.Checks, b.Checks))
            {
                throw new ShardMoveRefusedException($"Shard '{stray}' holds rows of this tenant that differ from the copy on '{target}'. Refusing to delete either; compare them by hand.");
            }

            await PurgeAsync(stray, ledger, ct);
            purged += a.Checks.Values.Sum(c => c.Rows);
        }

        await RecordAsync("shard.move.purged-strays", $"tenant={ledger:D} target={target} from={string.Join(",", strays)} rows={purged}", ct);
        return new ShardMoveReport(ShardMoveOutcome.PurgedStrayCopies, ledger, string.Join(",", strays), target, new Dictionary<string, long>(), 0, $"Verified and purged {purged} stray row(s) from {string.Join(", ", strays)}.", true);
    }

    // ── copy + verify ───────────────────────────────────────────────────────

    private sealed record Aborted(ShardMoveOutcome Outcome, string Detail);

    private sealed record CopyResult(IReadOnlyDictionary<string, long> Counts, int EncryptedValues, Aborted? Aborted);

    private async Task<CopyResult> CopyVerifyAsync(string source, string target, Guid ledger, ShardMoveHooks hooks, CancellationToken ct)
    {
        await using var src = await OpenAsync(source, ct);
        await using var srcTx = await src.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var plan = await PlanAsync(src, srcTx, ledger, ct);
        var snapshot = await ChecksAsync(src, srcTx, plan, ct);
        var encryptedSource = await EncryptedChecksAsync(src, srcTx, ledger, ct);

        await using var dst = await OpenAsync(target, ct);
        await using var dstTx = await dst.BeginTransactionAsync(ct);
        try
        {
            await DeleteAsync(dst, dstTx, plan, ledger, ct); // discard any partial copy from an interrupted run
            foreach (var table in plan.CopyOrder)
            {
                // COPY FROM is refused on a table with row-level security, so rows land in a temp staging table (no policies) and are INSERTed from there
                // (an INSERT is allowed under the explicit unscoped mode).
                await using (var create = new NpgsqlCommand($"CREATE TEMP TABLE {Q("shardmove_stage_" + table)} (LIKE {Q(table)} INCLUDING DEFAULTS) ON COMMIT DROP", dst, dstTx))
                {
                    await create.ExecuteNonQueryAsync(ct);
                }

                await using (var export = await src.BeginTextExportAsync($"COPY ({plan.Select(table)}) TO STDOUT (FORMAT csv)", ct))
                await using (var import = await dst.BeginTextImportAsync($"COPY {Q("shardmove_stage_" + table)} FROM STDIN (FORMAT csv)", ct))
                {
                    var buffer = new char[81920];
                    int n;
                    while ((n = await export.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await import.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                }

                await using (var insert = new NpgsqlCommand(InsertFromStage(plan, table), dst, dstTx))
                {
                    await insert.ExecuteNonQueryAsync(ct);
                }
            }

            if (hooks.AfterCopy is { } afterCopy)
            {
                await afterCopy(dst, dstTx);
            }

            var copied = await ChecksAsync(dst, dstTx, plan, ct);
            var encryptedTarget = await EncryptedChecksAsync(dst, dstTx, ledger, ct);
            var counts = snapshot.ToDictionary(kv => kv.Key, kv => kv.Value.Rows, StringComparer.Ordinal);
            if (!SameSnapshot(snapshot, copied) || !encryptedSource.SequenceEqual(encryptedTarget))
            {
                await dstTx.RollbackAsync(CancellationToken.None);
                var bad = snapshot.Keys.Where(t => !copied.TryGetValue(t, out var c) || c != snapshot[t]).ToList();
                return new CopyResult(counts, 0, new Aborted(ShardMoveOutcome.AbortedVerifyMismatch,
                    $"Verification failed (rolled back, the tenant is served from '{source}' again): " + (bad.Count > 0 ? "table(s) " + string.Join(", ", bad) : "encrypted values differ") + "."));
            }

            // Nothing may have written to the source through the fence while we copied.
            await srcTx.CommitAsync(ct);
            await using var recheck = await OpenAsync(source, ct);
            await using var recheckTx = await recheck.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            var now = await ChecksAsync(recheck, recheckTx, plan, ct);
            if (!SameSnapshot(snapshot, now))
            {
                await dstTx.RollbackAsync(CancellationToken.None);
                return new CopyResult(counts, 0, new Aborted(ShardMoveOutcome.AbortedWritesDuringFence,
                    $"The tenant's rows on '{source}' changed while they were being copied (a write got through the fence). Rolled back and unfenced; nothing was lost. Retry with a longer --fence-wait-seconds."));
            }

            await dstTx.CommitAsync(ct);
            return new CopyResult(counts, encryptedSource.Count, null);
        }
        catch
        {
            await dstTx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}

internal static class ShardMoveHookExtensions
{
    public static Task InvokeAsync(this Func<string, Task>? phase, string name) => phase is null ? Task.CompletedTask : phase(name);
}
