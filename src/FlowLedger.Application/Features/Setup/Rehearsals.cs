using System.Globalization;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// The pre-flight rehearsals hub (issue #338): four stages, in dependency order, each with a stored result (not run, passed, failed) and its action in the
/// wizard. Escrow and duplicate-tenant run here; Stripe and email stages are derived from their own steps plus the result their existing actions record.
/// Only non-secret values are persisted: pasted key material is compared in memory and discarded, exactly like the keys step's read-back.
/// </summary>
internal sealed partial class RehearsalService(
    ISetupStore store,
    TimeProvider clock,
    ILogger<RehearsalService> logger,
    IEscrowRehearsal? escrow = null,
    IDuplicateTenantRehearsal? duplicates = null,
    ISetupHost? host = null)
{
    /// <summary>ADR 0014: the second household tenant mirrors this many rows of the first.</summary>
    public const int ExpectedMirrorRows = 735;

    public const int MaxPastedKeyLength = 512;

    public static readonly TimeSpan MaxBackupAge = TimeSpan.FromMinutes(60);

    private const string DuplicateScope = "Primary shard only. Tenants on other shards (ADR 0023 P5) are neither detected nor removed here.";

    public async Task<RehearsalOverview> GetOverviewAsync(CancellationToken ct) => Build(await LoadAsync(ct));

    // ── 1. KEK / key escrow ──────────────────────────────────────────────────

    /// <summary>
    /// Proves the pasted escrow copy of the KEK (and, optionally, the directory key). Neither value is stored, logged, audited or returned; only pass or
    /// fail, the date and the key ids are kept. A failed proof is a normal answer (200 with <c>Proven=false</c>), recorded as failed.
    /// </summary>
    public async Task<SetupResult<EscrowRehearsalOutcome>> ProveEscrowAsync(string? kek, string? directoryKey, CancellationToken ct)
    {
        if (escrow is not { Available: true })
        {
            return SetupResult<EscrowRehearsalOutcome>.Fail(409, "Nothing to prove",
                "Column encryption and the tenant directory are off on this host, so there is no key-encryption key to rehearse. Switch them on first (see the Encryption and directory keys step).");
        }

        if (string.IsNullOrWhiteSpace(kek))
        {
            return SetupResult<EscrowRehearsalOutcome>.Fail(400, "Paste the KEK", "Fetch the key-encryption key from your escrow copy (not from this screen) and paste it.");
        }

        if (kek.Length > MaxPastedKeyLength || (directoryKey?.Length ?? 0) > MaxPastedKeyLength)
        {
            return SetupResult<EscrowRehearsalOutcome>.Fail(400, "That is not a key", "A key is one short line of base64 or hex.");
        }

        EscrowProof proof;
        try
        {
            proof = await escrow.ProveAsync(kek.Trim(), ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogEscrowFailed(logger, ex.GetType().Name);
            return SetupResult<EscrowRehearsalOutcome>.Fail(500, "The escrow check could not run", "See the server log for the error type, then try again.");
        }

        var lines = new List<string> { proof.Message };
        var passed = proof.Proven;
        string? directoryId = null;
        if (!string.IsNullOrWhiteSpace(directoryKey))
        {
            var configuredId = escrow.DirectoryKeyId;
            if (configuredId is null)
            {
                passed = false;
                lines.Add("Directory key: not configured on this host (TenantProtection__DirectoryKey or TenantProtection__DirectoryKeyFile), so there is nothing to compare it with.");
            }
            else if (string.Equals(SetupKeys.KeyId(directoryKey.Trim()), configuredId, StringComparison.Ordinal))
            {
                directoryId = configuredId;
                lines.Add($"Directory key: the escrow copy matches the configured key (id {directoryId}).");
            }
            else
            {
                passed = false;
                lines.Add($"Directory key: the escrow copy does not match the configured key (the configured key's id is {configuredId}). Fetch the right copy and try again.");
            }
        }
        else if (escrow.DirectoryKeyId is not null)
        {
            lines.Add("Directory key: not rehearsed this time. Paste it as well to prove that copy too.");
        }

        var detail = string.Join(" ", lines);
        await RehearsalFlags.RecordAsync(store, RehearsalStages.Escrow, clock.GetUtcNow(),
        [
            ("status", passed ? RehearsalState.Passed : RehearsalState.Failed),
            ("date", RehearsalFlags.Date(clock.GetUtcNow())),
            ("detail", detail),
            ("kek-id", proof.CurrentKekId),
            ("directory-id", directoryId),
        ], ct);
        return SetupResult<EscrowRehearsalOutcome>.Success(new EscrowRehearsalOutcome(passed, passed ? "Escrow proven." : "Escrow not proven.", lines, await GetOverviewAsync(ct)));
    }

    // ── 2. Duplicate tenant (ADR 0014) ───────────────────────────────────────

    /// <summary>Read-only: lists tenants and mirrored pairs, and records the result (no pair: passed; a pair: failed until it is removed).</summary>
    public async Task<SetupResult<DuplicateDetectionView>> DetectDuplicatesAsync(CancellationToken ct)
    {
        if (duplicates is null)
        {
            return SetupResult<DuplicateDetectionView>.Fail(409, "Not available", "The duplicate-tenant check is not available on this host.");
        }

        DuplicateDetection detection;
        BackupFacts? backup;
        try
        {
            detection = await duplicates.DetectAsync(ct);
            backup = await duplicates.LatestBackupAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDuplicatesFailed(logger, ex.GetType().Name);
            return SetupResult<DuplicateDetectionView>.Fail(500, "The check could not run", "See the server log for the error type, then try again.");
        }

        var now = clock.GetUtcNow();
        var found = detection.Pairs.Count;
        await RehearsalFlags.RecordAsync(store, RehearsalStages.Duplicates, now,
        [
            ("status", found == 0 ? RehearsalState.Passed : RehearsalState.Failed),
            ("date", RehearsalFlags.Date(now)),
            ("detail", found == 0
                ? "Checked: no two tenants mirror each other. Primary shard only."
                : $"{found.ToString(CultureInfo.InvariantCulture)} mirrored pair(s) found; remove the duplicate below (after a verified snapshot). Primary shard only."),
        ], ct);

        var inPair = detection.Pairs.SelectMany(p => new[] { p.TenantA, p.TenantB }).ToHashSet();
        var tenants = detection.Tenants.Select(t =>
        {
            var removable = inPair.Contains(t.Id) && !t.IsHousehold && !string.Equals(t.Status, "deleted", StringComparison.OrdinalIgnoreCase);
            return new DuplicateTenantView(
                t.Id, t.Status, t.CreatedUtc, t.Logins, t.Emails, t.LastLoginUtc, t.Accounts, t.Transactions, t.IsHousehold, inPair.Contains(t.Id),
                detection.Recommended == t.Id, removable, removable ? duplicates.ConfirmationTokenFor(t.Id) : null);
        }).ToList();
        var pairs = detection.Pairs.Select(p => new DuplicatePairView(p.TenantA, p.TenantB, p.RowsA, p.RowsB, p.Matched, p.Coverage, p.Matched == ExpectedMirrorRows)).ToList();
        return SetupResult<DuplicateDetectionView>.Success(new DuplicateDetectionView(
            tenants, pairs, detection.Reasoning, ExpectedMirrorRows, DuplicateScope, BackupView(backup, now), await GetOverviewAsync(ct)));
    }

    /// <summary>Takes a verified snapshot and restore drill now. The removal needs one from the last hour.</summary>
    public async Task<SetupResult<DuplicateSnapshotOutcome>> SnapshotAsync(CancellationToken ct)
    {
        if (duplicates is null)
        {
            return SetupResult<DuplicateSnapshotOutcome>.Fail(409, "Not available", "Snapshots are not available on this host.");
        }

        BackupFacts run;
        try
        {
            run = await duplicates.SnapshotAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDuplicatesFailed(logger, ex.GetType().Name);
            return SetupResult<DuplicateSnapshotOutcome>.Fail(500, "The snapshot could not run", "See the server log for the error type, then try again.");
        }

        var now = clock.GetUtcNow();
        var message = run.Verified
            ? "Verified snapshot taken and the restore drill passed. Keep that dump until you are certain."
            : $"The snapshot did not verify (backup {(run.Ok ? "ok" : "failed")}, restore drill {(run.DrillOk ? "ok" : "failed")}). {run.Error}".Trim();
        return SetupResult<DuplicateSnapshotOutcome>.Success(new DuplicateSnapshotOutcome(run.Verified, Truncate(message), BackupView(run, now), await GetOverviewAsync(ct)));
    }

    /// <summary>
    /// Erases one detected duplicate tenant. Refused (nothing changed) unless the escrow stage has passed, the operator typed the tenant's exact
    /// confirmation token, the tenant is part of a still-detected mirrored pair and not the household, and a verified backup under an hour old exists.
    /// </summary>
    public async Task<SetupResult<DuplicateRemovalView>> RemoveDuplicateAsync(Guid tenantId, string? confirmation, CancellationToken ct)
    {
        if (duplicates is null)
        {
            return SetupResult<DuplicateRemovalView>.Fail(409, "Not available", "The duplicate-tenant removal is not available on this host.");
        }

        var snapshot = await LoadAsync(ct);
        if (escrow is not { Available: true })
        {
            return SetupResult<DuplicateRemovalView>.Fail(409, "No key-encryption key to prove",
                "Removal needs the key escrow rehearsal passed first, and this host has no KEK (column encryption and the tenant directory are off). Switch them on, escrow the KEK and prove it, then remove.");
        }

        if (BuildEscrow(snapshot).State != RehearsalState.Passed)
        {
            return SetupResult<DuplicateRemovalView>.Fail(409, "Prove the key escrow first",
                "Removing a tenant is irreversible except from a backup, and a backup is only as good as the keys that open it. Pass the key escrow rehearsal (stage 1) first.");
        }

        if (!string.Equals(confirmation, duplicates.ConfirmationTokenFor(tenantId), StringComparison.Ordinal))
        {
            return SetupResult<DuplicateRemovalView>.Fail(400, "Confirmation does not match", "Type the exact confirmation token shown for that tenant. Nothing was changed.");
        }

        DuplicateRemoval removal;
        try
        {
            removal = await duplicates.RemoveAsync(tenantId, confirmation!, ct);
        }
        catch (RehearsalRefusedException ex)
        {
            return SetupResult<DuplicateRemovalView>.Fail(409, "Removal refused (nothing was changed)", ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDuplicatesFailed(logger, ex.GetType().Name);
            return SetupResult<DuplicateRemovalView>.Fail(500, "The removal could not complete", "See the server log for the error type. Check the tenant list again before retrying.");
        }

        var now = clock.GetUtcNow();
        var clean = removal.Executed && removal.TransactionsRemaining == 0;
        LogTenantRemoved(logger, tenantId, removal.Rows, removal.Files, removal.TransactionsRemaining ?? -1);
        var detail = $"Removed duplicate tenant {tenantId:D}: {removal.Rows.ToString(CultureInfo.InvariantCulture)} row(s) and {removal.Files.ToString(CultureInfo.InvariantCulture)} file(s) erased; "
                     + $"{(removal.TransactionsRemaining ?? -1).ToString(CultureInfo.InvariantCulture)} transaction(s) remain for it. Primary shard only.";
        await RehearsalFlags.RecordAsync(store, RehearsalStages.Duplicates, now,
        [
            ("status", clean ? RehearsalState.Passed : RehearsalState.Failed),
            ("date", RehearsalFlags.Date(now)),
            ("detail", detail),
        ], ct);
        return SetupResult<DuplicateRemovalView>.Success(new DuplicateRemovalView(
            clean, clean ? "Removed and verified: no transactions remain for that tenant." : "The tenant was erased but transactions still remain for it. Run the check again and investigate.",
            removal.Rows, removal.Files, removal.TransactionsRemaining, await GetOverviewAsync(ct)));
    }

    // ── internals ────────────────────────────────────────────────────────────

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        var states = (await store.LoadStatesAsync(ct)).ToDictionary(s => s.StepId, StringComparer.Ordinal);
        var values = (await store.LoadValuesAsync(ct)).ToDictionary(v => v.ConfigKey, StringComparer.Ordinal);
        return new Snapshot(states, values);
    }

    private RehearsalOverview Build(Snapshot snapshot)
    {
        var stages = new List<RehearsalStageView> { BuildEscrow(snapshot), BuildDuplicates(snapshot), BuildStripe(snapshot), BuildSmtp(snapshot) };
        if (host?.FossMode == true)
        {
            stages.RemoveAll(s => s.Id == RehearsalStages.Stripe);
            stages[^1] = stages[^1] with { Order = stages.Count };
        }

        var done = stages.Count(s => s.State is RehearsalState.Passed or RehearsalState.NotApplicable);
        return new RehearsalOverview(stages, done, stages.Count);
    }

    private RehearsalStageView BuildEscrow(Snapshot snapshot)
    {
        const string title = "Key escrow (KEK) rehearsal";
        var notes = new List<string>
        {
            KeyNote(snapshot, "secrets-key", "Secrets:EncryptionKey"),
            KeyNote(snapshot, "tenant-signing-key", "Api:TenantSigningKey"),
            "DataAdmin:Key is not a generated key, so it cannot be proved here. Escrow it too (and the previous KEKs after a rotation).",
        };
        if (escrow is not { Available: true })
        {
            return new RehearsalStageView(RehearsalStages.Escrow, 1, title, RehearsalState.NotRun, null,
                "No key-encryption key is configured (column encryption and the tenant directory are off), so there is nothing to prove yet. Duplicate-tenant removal stays refused until a KEK is configured, escrowed and proven here.",
                "Needs a KEK on this host: switch column encryption and the tenant directory on first.", notes);
        }

        var (state, date, detail) = Stored(snapshot, RehearsalStages.Escrow);
        if (state == RehearsalState.Passed && Flag(snapshot, RehearsalStages.Escrow, "kek-id") is { } provedId
            && !string.Equals(provedId, escrow.CurrentKekId, StringComparison.Ordinal))
        {
            (state, detail) = (RehearsalState.Failed, $"The running KEK changed since the last proof (proved {provedId}, running {escrow.CurrentKekId}). Escrow the new key and prove it again.");
        }

        return new RehearsalStageView(RehearsalStages.Escrow, 1, title, state, date, detail, null, notes);
    }

    private static string KeyNote(Snapshot snapshot, string purposeId, string configKey) =>
        snapshot.Flag(SetupRegistry.KeyBackupFlag(purposeId))
            ? $"{configKey}: escrow confirmed in this wizard."
            : $"{configKey}: escrow not confirmed in this wizard (keys you supplied yourself are never confirmed here). Make sure a copy is escrowed.";

    private RehearsalStageView BuildDuplicates(Snapshot snapshot)
    {
        const string title = "Duplicate tenant (ADR 0014)";
        var notes = new List<string> { $"ADR 0014 recorded {ExpectedMirrorRows.ToString(CultureInfo.InvariantCulture)} mirrored rows.", DuplicateScope };
        if (duplicates is null)
        {
            return new RehearsalStageView(RehearsalStages.Duplicates, 2, title, RehearsalState.NotApplicable, null, "Not available on this host.", null, notes);
        }

        var (state, date, detail) = Stored(snapshot, RehearsalStages.Duplicates);
        var escrowState = BuildEscrow(snapshot).State;
        var prerequisite = escrowState == RehearsalState.Passed
            ? null
            : "Prove the key escrow (stage 1) first: checking and snapshotting work now, but removal is refused until the escrow proof has passed.";
        return new RehearsalStageView(RehearsalStages.Duplicates, 2, title, state, date, detail, prerequisite, notes);
    }

    private static RehearsalStageView BuildStripe(Snapshot snapshot)
    {
        const string title = "Stripe (test mode)";
        var notes = new List<string>
        {
            "Runs against your Stripe test-mode key. Switching to live keys and registering for Stripe Tax stay manual in the Stripe dashboard.",
        };
        var step = snapshot.States.GetValueOrDefault(SetupRegistry.Stripe);
        var (stored, date, detail) = Stored(snapshot, RehearsalStages.Stripe);
        if (Flag(snapshot, RehearsalStages.Stripe, "mode") == "live")
        {
            notes.Add("The last provisioning used a live-mode key. Rehearse in test mode first.");
        }

        string state;
        if (step?.Status == SetupStepStatus.Failed || stored == RehearsalState.Failed)
        {
            state = RehearsalState.Failed;
            if (stored != RehearsalState.Failed)
            {
                detail = "The Stripe step's last check failed: " + (step?.LastError ?? "see that step.");
            }
        }
        else if (step?.Status == SetupStepStatus.Verified && stored == RehearsalState.Passed)
        {
            state = RehearsalState.Passed;
        }
        else
        {
            state = RehearsalState.NotRun;
            detail = step?.Status == SetupStepStatus.Verified
                ? "The Stripe step is verified. Preview, then create, the Stripe objects below."
                : "Save and verify the Stripe step first, then preview and create the Stripe objects below.";
        }

        var prerequisite = step?.Status == SetupStepStatus.Verified ? null : "Needs the Stripe step saved (secret key) first.";
        return new RehearsalStageView(RehearsalStages.Stripe, 3, title, state, state == RehearsalState.NotRun ? null : date, detail, prerequisite, notes);
    }

    private static RehearsalStageView BuildSmtp(Snapshot snapshot)
    {
        const string title = "Email (SMTP)";
        var step = snapshot.States.GetValueOrDefault(SetupRegistry.Smtp);
        var send = Flag(snapshot, RehearsalStages.Smtp, "send-status");
        var sendDate = DateOf(Flag(snapshot, RehearsalStages.Smtp, "send-date"));
        var dns = Flag(snapshot, RehearsalStages.Smtp, "dns-status");
        var dnsDate = DateOf(Flag(snapshot, RehearsalStages.Smtp, "dns-date"));
        var notes = new List<string>();
        if (dns is not null)
        {
            notes.Add($"DNS check (SPF, DKIM, DMARC): {dns}{(dnsDate is { } d ? ", " + d.ToString("u", CultureInfo.InvariantCulture) : string.Empty)}. {Flag(snapshot, RehearsalStages.Smtp, "dns-detail")}".Trim());
        }
        else
        {
            notes.Add("DNS check (SPF, DKIM, DMARC): not run. It does not gate this stage, but unsigned mail is likely to land in spam.");
        }

        string state;
        string detail;
        if (step?.Status == SetupStepStatus.Failed || send == RehearsalState.Failed)
        {
            state = RehearsalState.Failed;
            detail = send == RehearsalState.Failed
                ? "The last test email failed: " + (Flag(snapshot, RehearsalStages.Smtp, "send-detail") ?? "see the Email step.")
                : "The Email step's last check failed: " + (step?.LastError ?? "see that step.");
        }
        else if (step?.Status == SetupStepStatus.Verified && send == RehearsalState.Passed)
        {
            state = RehearsalState.Passed;
            detail = Flag(snapshot, RehearsalStages.Smtp, "send-detail") ?? "A test email was accepted by the server.";
        }
        else
        {
            state = RehearsalState.NotRun;
            detail = step?.Status == SetupStepStatus.Verified
                ? "The Email step is verified. Send a test email and run the DNS check below."
                : "Save and verify the Email step first, then send a test email and run the DNS check below.";
        }

        var prerequisite = step?.Status == SetupStepStatus.Verified ? null : "Needs the Email (SMTP) step saved and verified first.";
        return new RehearsalStageView(RehearsalStages.Smtp, 4, title, state, state == RehearsalState.NotRun ? null : sendDate, detail, prerequisite, notes);
    }

    private static (string State, DateTimeOffset? Date, string Detail) Stored(Snapshot snapshot, string stage)
    {
        var status = Flag(snapshot, stage, "status");
        if (status is not (RehearsalState.Passed or RehearsalState.Failed))
        {
            return (RehearsalState.NotRun, null, "Not run yet.");
        }

        return (status, DateOf(Flag(snapshot, stage, "date")), Flag(snapshot, stage, "detail") ?? string.Empty);
    }

    private static string? Flag(Snapshot snapshot, string stage, string name) => snapshot.FlagValue(SetupRegistry.RehearsalFlag(stage, name));

    private static DateTimeOffset? DateOf(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private static DuplicateBackupView BackupView(BackupFacts? run, DateTimeOffset now)
    {
        if (run is null)
        {
            return new DuplicateBackupView(null, false, false, null);
        }

        var age = now - run.FinishedUtc;
        return new DuplicateBackupView(run.FinishedUtc, run.Verified, run.Verified && age <= MaxBackupAge, (int)Math.Max(0, age.TotalMinutes));
    }

    private static string Truncate(string message) => message.Length > 400 ? message[..400] : message;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Escrow rehearsal threw {ExceptionType}.")]
    private static partial void LogEscrowFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Duplicate-tenant rehearsal threw {ExceptionType}.")]
    private static partial void LogDuplicatesFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Setup rehearsal: duplicate tenant {TenantId} removed ({Rows} rows, {Files} files, {Remaining} transactions remaining).")]
    private static partial void LogTenantRemoved(ILogger logger, Guid tenantId, int rows, int files, int remaining);

    private sealed class Snapshot(Dictionary<string, SetupStepState> states, Dictionary<string, SetupStoredValue> values)
    {
        public Dictionary<string, SetupStepState> States { get; } = states;

        public string? FlagValue(string key) => values.TryGetValue(key, out var v) ? v.Value : null;

        public bool Flag(string key) => string.Equals(FlagValue(key), "true", StringComparison.Ordinal);
    }
}
