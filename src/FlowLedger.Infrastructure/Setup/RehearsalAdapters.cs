using System.Globalization;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// Adapts <see cref="KeyLifecycle.VerifyEscrowAsync"/> to the wizard's escrow rehearsal port (issue #338). The pasted key is parsed into a byte array, handed to
/// the check and zeroed; no message built here contains it. The check itself writes one audit row with key ids and counts, never key material.
/// </summary>
internal sealed class KeyLifecycleEscrowRehearsal(KeyLifecycle? lifecycle, IKeyProvider? provider, IConfiguration configuration) : IEscrowRehearsal
{
    public bool Available => lifecycle is not null && provider is not null;

    public string? CurrentKekId => provider?.CurrentKekId;

    /// <summary>The same sources the directory store reads its key from: the inline value, else the first valid line of the key file.</summary>
    public string? DirectoryKeyId
    {
        get
        {
            var inline = configuration["TenantProtection:DirectoryKey"];
            if (!string.IsNullOrWhiteSpace(inline))
            {
                return SetupKeys.KeyId(inline.Trim());
            }

            var path = configuration["TenantProtection:DirectoryKeyFile"];
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var line = File.ReadAllLines(path).Select(l => l.Trim()).FirstOrDefault(l => SecretBox.TryParseKey(l) is not null);
            return line is null ? null : SetupKeys.KeyId(line);
        }
    }

    public async Task<EscrowProof> ProveAsync(string pastedKek, CancellationToken ct)
    {
        if (lifecycle is null)
        {
            throw new InvalidOperationException("Key lifecycle is not enabled.");
        }

        var key = SecretBox.TryParseKey(pastedKek);
        if (key is null)
        {
            return new EscrowProof("invalid-key",
                "That is not a valid key-encryption key. Expect the 32-byte key as one line of base64 (the line from your escrow file).", null, CurrentKekId, 0, 0, 0, 0);
        }

        try
        {
            var report = await lifecycle.VerifyEscrowAsync(key, ct);
            return new EscrowProof(report.Proven ? "proven" : "not-proven", Describe(report), report.EscrowKekId, report.CurrentKekId, report.KeysTotal, report.Unwrapped, report.OnOtherKek, report.Failures.Count);
        }
        finally
        {
            Array.Clear(key);
        }
    }

    private static string Describe(KekEscrowReport report)
    {
        var count = (int n) => n.ToString(CultureInfo.InvariantCulture);
        if (!report.MatchesCurrentKek)
        {
            return $"KEK: the escrow copy (id {report.EscrowKekId}) is not the key this host runs with (id {report.CurrentKekId}). Fetch the right copy, or escrow the current key.";
        }

        if (report.OnOtherKek > 0)
        {
            return $"KEK: the escrow copy is the running key (id {report.EscrowKekId}), but {count(report.OnOtherKek)} wrapped data key(s) are under a different, older KEK that must be escrowed too (or re-wrapped with the KEK rotation command).";
        }

        if (report.Failures.Count > 0)
        {
            return $"KEK: the escrow copy has the running key's id ({report.EscrowKekId}) but {count(report.Failures.Count)} of {count(report.KeysTotal)} wrapped data key(s) did not unwrap with it. The copy is damaged: do not rely on it.";
        }

        return report.KeysTotal == 0
            ? $"KEK: the escrow copy is the running key (id {report.EscrowKekId}). There are no wrapped data keys yet, so only the key id could be proven."
            : $"KEK: proven. The escrow copy is the running key (id {report.EscrowKekId}) and unwrapped all {count(report.Unwrapped)} wrapped data key(s) by itself.";
    }
}

/// <summary>Adapts <see cref="DuplicateTenantCleanup"/> (ADR 0014) to the wizard's rehearsal port: the same detect, snapshot and remove as the CLI.</summary>
internal sealed class DuplicateTenantRehearsal(DuplicateTenantCleanup cleanup) : IDuplicateTenantRehearsal
{
    public async Task<DuplicateDetection> DetectAsync(CancellationToken ct)
    {
        // Deconstructed: this adapter reads the report record, not the host-wide tenants table (the scope guard greps for member access by DbSet name).
        var (profiles, pairs, recommended, reasoning) = await cleanup.DetectAsync(ct);
        return new DuplicateDetection(
            [.. profiles.Select(t => new DuplicateTenantInfo(t.Id, t.Status, t.CreatedUtc, t.Logins, t.Emails, t.LastLoginUtc, t.Accounts, t.Transactions, t.IsHousehold))],
            [.. pairs.Select(p => new DuplicatePairInfo(p.TenantA, p.TenantB, p.RowsA, p.RowsB, p.Matched, p.Coverage))],
            recommended,
            reasoning);
    }

    public async Task<BackupFacts?> LatestBackupAsync(CancellationToken ct) => Facts(await cleanup.LatestBackupAsync(ct));

    public async Task<BackupFacts> SnapshotAsync(CancellationToken ct) => Facts(await cleanup.SnapshotAsync(ct))!;

    public string ConfirmationTokenFor(Guid tenantId) => DuplicateTenantCleanup.ConfirmationTokenFor(tenantId);

    public async Task<DuplicateRemoval> RemoveAsync(Guid tenantId, string confirmation, CancellationToken ct)
    {
        try
        {
            var outcome = await cleanup.RemoveAsync(tenantId, confirmation, DuplicateTenantCleanup.DefaultMaxBackupAge, ct);
            return new DuplicateRemoval(outcome.Executed, outcome.Erasure?.TotalRows ?? 0, outcome.Erasure?.FilesDeleted ?? 0, outcome.TransactionsRemaining);
        }
        catch (DuplicateCleanupRefusedException ex)
        {
            throw new RehearsalRefusedException(ex.Message.Replace("--duplicate-tenant-cleanup --snapshot", "Snapshot", StringComparison.Ordinal));
        }
        catch (TenantErasureRefusedException ex)
        {
            throw new RehearsalRefusedException(ex.Message);
        }
    }

    private static BackupFacts? Facts(BackupRunResult? run) =>
        run is null ? null : new BackupFacts(run.FinishedUtc, run.Ok, run.DrillOk == true, run.Error);
}
