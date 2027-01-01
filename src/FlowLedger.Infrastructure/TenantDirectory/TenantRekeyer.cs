using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>Why a re-key was not started or not finished (the tenant is left as it was, or fenced and resumable when the failure came after the fence).</summary>
internal sealed class RekeyRefusedException(string message) : InvalidOperationException(message);

/// <summary>Raised by a test hook to simulate a crash between phases; the directory state is left exactly as a crash would leave it.</summary>
internal sealed class RekeyInterruptedException(string phase) : InvalidOperationException($"Interrupted after '{phase}'.");

/// <summary>Test seams: <see cref="Phase"/> runs after each durable phase (it may throw to simulate a crash); <see cref="AfterWrite"/> runs inside the shard transaction before verification.</summary>
internal sealed record RekeyHooks(Func<string, Task>? Phase = null, Func<NpgsqlConnection, NpgsqlTransaction, Task>? AfterWrite = null);

internal enum RekeyDirection
{
    /// <summary>Legacy ledger id to the HMAC-derived id.</summary>
    Forward,

    /// <summary>The rollback: the HMAC-derived id back to the legacy id (kept in <c>directory.tenants.legacy_tenant_id</c>).</summary>
    Back,
}

internal enum RekeyOutcome
{
    DryRun,
    Done,
    AlreadyDone,
    AbortedVerifyMismatch,
}

/// <param name="Artifact">Path of the rollback artifact written for a real run (never contains a tenant id).</param>
internal sealed record RekeyReport(
    RekeyOutcome Outcome, RekeyDirection Direction, Guid TenantRef, string Shard, IReadOnlyDictionary<string, long> Rows, int EncryptedValues, int SecretsResealed,
    int HostRows, int KeyVersionsCopied, string Detail, bool Resumed, string? Artifact, IReadOnlyList<string> Warnings);

/// <param name="Offline">Required with sharding off: the operator asserts the api and worker are stopped (there is no directory fence to hold them off).</param>
/// <param name="ArtifactDirectory">Where the rollback artifact is written, outside both databases.</param>
/// <param name="SnapshotRoot">Where the verified pre-change snapshots go (default: the backup root).</param>
/// <param name="SkipSnapshot">Tests only: the command never offers it.</param>
/// <param name="AllowUnreadableSecrets">Proceed although some stored secrets do not open with the configured Secrets key (they stay bound to the old id and so stay unreadable). Default: refuse, because a wrong or missing key looks exactly like that.</param>
/// <param name="FenceWait">Overrides the default wait for processes to drop their cached view of the tenant.</param>
internal sealed record RekeyOptions(bool DryRun, bool Offline, string ArtifactDirectory, string? SnapshotRoot = null, bool SkipSnapshot = false, TimeSpan? FenceWait = null, bool AllowUnreadableSecrets = false);

/// <summary>
/// Re-keys one tenant's ledger id from the legacy random id to the HMAC derivation of its directory <c>tenant_ref</c> (issue #315, ADR 0023 P2), or back
/// (the rollback). The ledger id is bound into: every tenant row, the AAD of column envelopes and SecretBox values, the wrap of the tenant's DEKs, the HKDF
/// salt of blind fingerprints and the host registry/login rows, so all of them move together. Protocol, in order (each step is idempotent and the directory state
/// is the durable resume marker, so running the same command again finishes an interrupted run):
/// <list type="number">
/// <item><b>Refuse unless safe</b>: household tenant, tenant with one id only, sharding off without <c>--offline</c>, an unclassified table, a sync running (its writes cannot be fenced).</item>
/// <item><b>Snapshot</b>: a verified snapshot of the tenant's shard, the host database and the directory, before the first change. The run does not start if it fails to verify.</item>
/// <item><b>Fence</b>: the directory records the in-flight state (both ids refused by <see cref="LedgerIdentityCache"/>) and, with sharding on, the shard marker <c>rekey:&lt;shard&gt;</c>.</item>
/// <item><b>Keys</b>: every DEK version is copied to the new id (re-wrapped: the wrap binds the id). The old keys stay, they are what a rollback copies back.</item>
/// <item><b>Shard</b>, one transaction: every envelope is opened under the old context and sealed under the new one, SecretBox values likewise, then <c>tenant_id</c> is rewritten in every tenant table. Counts, per-table row hashes (every column except the id and the re-sealed ones) and a plaintext digest of every re-sealed column are compared before commit; a mismatch rolls back and lifts the fence.</item>
/// <item><b>Host</b>, one transaction on primary: the registry row, logins' home tenant, link codes and audit rows follow the tenant.</item>
/// <item><b>Flip</b>: the directory state becomes <c>rekeyed</c> (or null after a rollback), the blind fingerprint salt is recorded, the fence lifts.</item>
/// </list>
/// What it does not move: raw archive objects (their storage keys are referenced elsewhere and their AAD is taken from the key path, so they stay readable under the old id; see the runbook).
/// </summary>
internal sealed partial class TenantRekeyer(
    LedgerShards shards, ITenantShardResolver resolver, DirectoryDb directory, ILedgerTenantIdDeriver deriver, LedgerIdentityCache identities,
    TenantKeyManager? keys, IEnvelopeCipher? cipher, SecretKeyRing secretsRing, ITenantErasure erasure, IAuditLog? audit, TimeProvider clock, TimeSpan defaultFenceWait,
    IPluginRegistry? pluginRegistry = null)
{
    private readonly IPluginRegistry plugins = pluginRegistry ?? PluginSecretPurpose.Default;
    private const string OperatorActor = "operator-cli";
    private static readonly JsonSerializerOptions ArtifactJson = new() { WriteIndented = true };

    public async Task<RekeyReport> RunAsync(Guid tenantRefOrLegacyId, RekeyDirection requested, RekeyOptions options, RekeyHooks? hooks, CancellationToken ct)
    {
        hooks ??= new RekeyHooks();
        var record = await ReadRecordAsync(tenantRefOrLegacyId, ct);
        var direction = requested;
        var resumed = false;
        switch (record.LedgerRekeyState)
        {
            case LedgerIdentity.Forward or LedgerIdentity.Back:
                direction = record.LedgerRekeyState == LedgerIdentity.Forward ? RekeyDirection.Forward : RekeyDirection.Back;
                if (direction != requested)
                {
                    throw new RekeyRefusedException($"A {record.LedgerRekeyState} re-key is in flight for this tenant. Re-run that same operation to finish it; a different one is refused.");
                }

                resumed = true;
                break;
            case LedgerIdentity.Rekeyed when requested == RekeyDirection.Forward:
                return Done(RekeyOutcome.AlreadyDone, requested, record.TenantRef, "", "The tenant's ledger already uses its derived id.");
            case not LedgerIdentity.Rekeyed when requested == RekeyDirection.Back:
                throw new RekeyRefusedException("The tenant is not re-keyed, so there is nothing to roll back.");
        }

        if (record.LegacyTenantId is not { } legacy)
        {
            throw new RekeyRefusedException("The tenant never had a legacy ledger id (it was created after the split), so it already uses its derived id.");
        }

        var derived = deriver.Derive(record.TenantRef);
        var (from, to) = direction == RekeyDirection.Forward ? (legacy, derived) : (derived, legacy);
        if (erasure.RefusalFor(legacy) is { } household)
        {
            throw new RekeyRefusedException($"{household} The household tenant's id is pinned in configuration (Tenancy:LegacyTenantId), so it keeps its id.");
        }

        var shard = await ShardOfAsync(record.TenantRef, ct);
        if (!shards.Enabled && !options.Offline && !options.DryRun)
        {
            throw new RekeyRefusedException("TenantProtection:Sharding is off, so there is no directory fence that holds the api and worker off this tenant. Stop the api and worker, then pass --offline.");
        }

        if (keys is null && cipher is null && !options.DryRun && HasEnvelopes(await DescribeAsync(shard, from, to, ct)))
        {
            throw new RekeyRefusedException("The tenant holds encrypted values but TenantEncryption is not enabled here (no KEK), so they cannot be re-sealed. Run with the production encryption settings.");
        }

        var wait = options.FenceWait ?? (options.Offline ? TimeSpan.Zero : defaultFenceWait);
        if (wait < TimeSpan.Zero || wait > ShardMover.MaxFenceWait)
        {
            throw new RekeyRefusedException($"The fence wait must be between 0 and {ShardMover.MaxFenceWait.TotalMinutes:0} minutes.");
        }

        var described = await DescribeAsync(shard, from, to, ct);
        if (options.DryRun)
        {
            return Dry(direction, record.TenantRef, shard, described, resumed, wait);
        }

        if (described.TargetRows > 0 && described.SourceRows > 0)
        {
            throw new RekeyRefusedException("Rows exist under both the old and the new id on the tenant's shard. Refusing to merge them; this is not a state a re-key produces.");
        }

        await using var rekeyLock = await PostgresAdvisoryLock.TryAcquireAsync(shards.PrimaryConnectionString, "flowledger:tenant-rekey:" + record.TenantRef.ToString("N"), ct)
            ?? throw new RekeyRefusedException("Another re-key of this tenant is running.");
        await using var syncLock = await PostgresAdvisoryLock.TryAcquireAsync(shards.PrimaryConnectionString, "flowledger-sync:" + from, ct)
            ?? throw new RekeyRefusedException("A provider sync for this tenant is running, so its writes cannot be fenced right now. Retry when it has finished.");

        var artifact = new ArtifactWriter(options.ArtifactDirectory, record.TenantRef, direction, clock.GetUtcNow(), resumed);
        var naming = to; // audit and artifact name the tenant by the id that outlives the operation's retirement of the other one (never both, never a pair)
        var previousState = record.LedgerRekeyState;
        var fenceState = direction == RekeyDirection.Forward ? LedgerIdentity.Forward : LedgerIdentity.Back;
        var settled = direction == RekeyDirection.Forward ? LedgerIdentity.Rekeyed : null;

        if (!resumed)
        {
            artifact.Phase("start", new { shard, rows = described.SourceCounts, encrypted = described.EncryptedColumns, secrets = described.SecretRows });
            if (!options.SkipSnapshot)
            {
                var snapshots = await TakeSnapshotsAsync(shard, options.SnapshotRoot ?? DatabaseSnapshotService.DefaultBackupRoot(), ct);
                artifact.Phase("snapshot", new { snapshots });
            }

            await BeginAsync(record.TenantRef, shard, fenceState, ct);
            await RecordAsync("tenant.rekey.fenced", $"tenant={naming:D} direction={direction}", ct);
        }

        InvalidateCaches(from, to);
        await hooks.Phase.RunPhaseAsync("fenced");
        var warnings = new List<string>();

        try
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct); // let every process's cached view of the tenant lapse: from here it resolves to the fence everywhere
            }

            var copied = keys?.CopyKeys(from, to) ?? 0;
            artifact.Phase("keys", new { versionsCopied = copied });
            await hooks.Phase.RunPhaseAsync("keys");

            var shardResult = await RewriteShardAsync(shard, from, to, options.AllowUnreadableSecrets, hooks, ct);
            if (shardResult.Aborted is { } aborted)
            {
                await EndAsync(record.TenantRef, shard, previousState, keepIndexSalt: previousState == LedgerIdentity.Rekeyed, from: null, ct);
                InvalidateCaches(from, to);
                await RecordAsync("tenant.rekey.aborted", $"tenant={naming:D} direction={direction} reason=verify", ct);
                artifact.Phase("aborted", new { aborted });
                return new RekeyReport(RekeyOutcome.AbortedVerifyMismatch, direction, record.TenantRef, shard, shardResult.Rows, 0, 0, 0, copied, aborted, resumed, artifact.Path, warnings);
            }

            artifact.Phase("shard", new { rows = shardResult.Rows, shardResult.PreDigest, shardResult.PostDigest, shardResult.EncryptedValues, shardResult.SecretsResealed, shardResult.AlreadyMoved });
            await hooks.Phase.RunPhaseAsync("shard");

            var hostRows = await RewriteHostAsync(from, to, ct);
            artifact.Phase("host", new { rows = hostRows });
            await hooks.Phase.RunPhaseAsync("host");

            await EndAsync(record.TenantRef, shard, settled, keepIndexSalt: false, from: direction == RekeyDirection.Forward ? from : null, ct);
            InvalidateCaches(from, to);
            await RecordAsync("tenant.rekey.complete", $"tenant={naming:D} direction={direction} rows={shardResult.Rows.Values.Sum()} host={hostRows} encrypted={shardResult.EncryptedValues}", ct);
            artifact.Phase("done", new { state = settled ?? "legacy" });
            if (shardResult.SecretsUnreadable > 0)
            {
                warnings.Add($"{shardResult.SecretsUnreadable} stored secret(s) could not be opened under the old id before the change (already unreadable); they were left as they were.");
            }

            warnings.Add("Raw archive objects keep their storage keys (filed under the old id) and stay readable; tenant erasure also clears the old-id folder while the directory holds legacy_tenant_id (#347).");
            return new RekeyReport(RekeyOutcome.Done, direction, record.TenantRef, shard, shardResult.Rows, shardResult.EncryptedValues, shardResult.SecretsResealed, hostRows, copied,
                $"{(direction == RekeyDirection.Forward ? "Re-keyed" : "Rolled back")} {shardResult.Rows.Values.Sum()} ledger row(s) in {shardResult.Rows.Count} table(s), {hostRows} host row(s); {shardResult.EncryptedValues} encrypted value(s) and {shardResult.SecretsResealed} secret(s) re-sealed and verified.",
                resumed, artifact.Path, warnings);
        }
        finally
        {
            InvalidateCaches(from, to);
        }
    }

    // ── directory state ─────────────────────────────────────────────────────

    private async Task<DirectoryTenantRecord> ReadRecordAsync(Guid given, CancellationToken ct)
    {
        await using var db = directory.Create();
        return await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.TenantRef == given, ct)
            ?? await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.LegacyTenantId == given, ct)
            ?? throw new RekeyRefusedException($"No tenant {given:D} in the directory (pass the tenant_ref, or the legacy ledger id of a tenant that was not re-keyed yet).");
    }

    private async Task<string> ShardOfAsync(Guid tenantRef, CancellationToken ct)
    {
        if (!shards.Enabled)
        {
            return LedgerShards.Primary;
        }

        await using var db = directory.Create();
        var name = await db.Shards.AsNoTracking().Where(s => s.TenantRef == tenantRef).Select(s => s.ShardName).FirstOrDefaultAsync(ct) ?? LedgerShards.Primary;
        if (name.StartsWith(TenantMovingException.RekeyPrefix, StringComparison.Ordinal))
        {
            name = name[TenantMovingException.RekeyPrefix.Length..];
        }
        else if (TenantMovingException.IsMarker(name))
        {
            throw new RekeyRefusedException("The tenant is being moved between shards. Finish or roll back the move first.");
        }

        return shards.Contains(name) ? name : throw new RekeyRefusedException($"The tenant's shard '{name}' has no connection string here.");
    }

    /// <summary>Records the in-flight state and (sharding on) fences the tenant, in one directory transaction.</summary>
    private async Task BeginAsync(Guid tenantRef, string shard, string state, CancellationToken ct)
    {
        await using var db = directory.Create();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = clock.GetUtcNow();
            if (shards.Enabled)
            {
                if (!await db.Shards.AnyAsync(x => x.TenantRef == tenantRef, ct))
                {
                    db.Shards.Add(new DirectoryShardRecord { TenantRef = tenantRef, ShardName = LedgerShards.Primary, AssignedUtc = now });
                    await db.SaveChangesAsync(ct);
                }

                var rows = await db.Shards.Where(x => x.TenantRef == tenantRef && x.ShardName == shard)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.ShardName, TenantMovingException.RekeyMarker(shard)).SetProperty(x => x.AssignedUtc, now), ct);
                if (rows != 1)
                {
                    throw new RekeyRefusedException("The tenant's shard assignment changed while the re-key was starting. Nothing was changed; retry.");
                }
            }

            await db.Set<DirectoryTenantRecord>().Where(t => t.TenantRef == tenantRef).ExecuteUpdateAsync(set => set.SetProperty(t => t.LedgerRekeyState, state), ct);
            await tx.CommitAsync(ct);
        });
    }

    /// <summary>Settles the state (<c>rekeyed</c>, or null) and lifts the fence, in one directory transaction. A forward re-key records the legacy id as the blind fingerprint salt.</summary>
    private async Task EndAsync(Guid tenantRef, string shard, string? state, bool keepIndexSalt, Guid? from, CancellationToken ct)
    {
        await using var db = directory.Create();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = clock.GetUtcNow();
            var tenants = db.Set<DirectoryTenantRecord>().Where(t => t.TenantRef == tenantRef);
            if (from is { } salt)
            {
                await tenants.ExecuteUpdateAsync(set => set.SetProperty(t => t.LedgerRekeyState, state).SetProperty(t => t.LedgerIndexSalt, (Guid?)salt).SetProperty(t => t.LedgerRekeyedUtc, (DateTimeOffset?)now), ct);
            }
            else if (keepIndexSalt)
            {
                await tenants.ExecuteUpdateAsync(set => set.SetProperty(t => t.LedgerRekeyState, state), ct);
            }
            else
            {
                await tenants.ExecuteUpdateAsync(set => set.SetProperty(t => t.LedgerRekeyState, state).SetProperty(t => t.LedgerIndexSalt, (Guid?)null).SetProperty(t => t.LedgerRekeyedUtc, (DateTimeOffset?)null), ct);
            }

            if (shards.Enabled)
            {
                await db.Shards.Where(x => x.TenantRef == tenantRef && x.ShardName == TenantMovingException.RekeyMarker(shard))
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.ShardName, shard).SetProperty(x => x.AssignedUtc, now), ct);
            }

            await tx.CommitAsync(ct);
        });
    }

    private void InvalidateCaches(Guid from, Guid to)
    {
        resolver.Invalidate(from);
        resolver.Invalidate(to);
        identities.Refresh();
        keys?.Forget(from);
        keys?.Forget(to);
    }

    private async Task RecordAsync(string action, string detail, CancellationToken ct)
    {
        if (audit is not null)
        {
            // No tenant id column value (erasure removes a tenant's audit rows; a record of a re-key outlives it), and only ever ONE of the two ids in the text,
            // never an old/new pair: the ledger and its audit trail must not be able to name the directory mapping.
            await audit.AppendAsync(new AuditEvent(action, OperatorActor, null, detail, null, null, null, clock.GetUtcNow()), ct);
        }
    }

    // ── snapshot ────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<string>> TakeSnapshotsAsync(string shard, string root, CancellationToken ct)
    {
        var made = new List<string>();
        var targets = new List<(string Label, string Connection, string Schema)> { ("host", shards.PrimaryConnectionString, "public"), ("directory", directory.ConnectionString, "directory") };
        if (shard != LedgerShards.Primary)
        {
            targets.Insert(1, ("shard-" + shard, shards.ConnectionString(shard), "public"));
        }

        foreach (var (label, connection, schema) in targets)
        {
            var (dir, _) = await new DatabaseSnapshotService(connection, schema).CreateAsync(root, "pre tenant re-key (issue #315)", "prerekey-" + label, ct);
            var verified = await DatabaseSnapshotService.VerifyAsync(dir, ct);
            if (!verified.Ok)
            {
                throw new RekeyRefusedException($"The pre-change snapshot of {label} did not verify ({string.Join("; ", verified.Problems)}). Nothing was changed.");
            }

            made.Add(dir);
        }

        return made;
    }

    // ── report helpers ──────────────────────────────────────────────────────

    private static bool HasEnvelopes(Described d) => d.EncryptedColumns.Values.Any(v => v > 0);

    private static RekeyReport Done(RekeyOutcome outcome, RekeyDirection direction, Guid tenantRef, string shard, string detail) =>
        new(outcome, direction, tenantRef, shard, new Dictionary<string, long>(), 0, 0, 0, 0, detail, false, null, []);

    private RekeyReport Dry(RekeyDirection direction, Guid tenantRef, string shard, Described d, bool resumed, TimeSpan wait)
    {
        var encrypted = (int)d.EncryptedColumns.Values.Sum();
        var notes = new List<string>();
        if (d.TargetRows > 0 && d.SourceRows > 0)
        {
            notes.Add("Rows exist under both ids on the shard: a real run would be refused.");
        }

        if (!shards.Enabled)
        {
            notes.Add("Sharding is off: a real run needs --offline (api and worker stopped).");
        }

        return new RekeyReport(RekeyOutcome.DryRun, direction, tenantRef, shard, d.SourceCounts, encrypted, d.SecretRows, d.HostRows, d.KeyVersions,
            $"Would {(direction == RekeyDirection.Forward ? "re-key" : "roll back")} {d.SourceRows} ledger row(s) in {d.SourceCounts.Count} table(s) on '{shard}' ({d.TargetRows} already under the target id), " +
            $"re-seal {encrypted} encrypted value(s) and {d.SecretRows} stored secret(s), move {d.HostRows} host row(s) and copy {d.KeyVersions} data key version(s). " +
            $"Takes a verified snapshot first; fence wait {wait.TotalSeconds:0}s.", resumed, null, notes);
    }

    private sealed class ArtifactWriter
    {
        private readonly List<object> _phases = [];
        private readonly object _header;

        public ArtifactWriter(string directory, Guid tenantRef, RekeyDirection direction, DateTimeOffset now, bool resumed)
        {
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, $"tenant-rekey-{tenantRef:N}-{direction.ToString().ToLowerInvariant()}-{now:yyyyMMddHHmmss}{(resumed ? "-resumed" : string.Empty)}.json");
            _header = new
            {
                note = "Rollback artifact (issue #315). Holds the directory tenant_ref and per-phase digests only: no ledger tenant id, so it can sit next to backups. To undo: run --tenant-rekey <tenant_ref> --rollback with the same keys; the ids are recomputed from the directory.",
                tenantRef = tenantRef.ToString("D"),
                direction = direction.ToString(),
                startedUtc = now,
                resumed,
            };
        }

        public string Path { get; }

        public void Phase(string name, object detail)
        {
            _phases.Add(new { phase = name, atUtc = DateTimeOffset.UtcNow, detail });
            File.WriteAllText(Path, JsonSerializer.Serialize(new { header = _header, phases = _phases }, ArtifactJson));
        }
    }
}

internal static class RekeyHookExtensions
{
    public static Task RunPhaseAsync(this Func<string, Task>? phase, string name) => phase is null ? Task.CompletedTask : phase(name);
}
