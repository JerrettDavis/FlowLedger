using System.Security.Cryptography;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>What a KEK rotation found and did. In a dry run <see cref="Rewrapped"/> is what a real run would rewrite.</summary>
internal sealed record KekRotationReport(bool DryRun, string CurrentKekId, int Tenants, int KeysTotal, int KeysOnOtherKek, int Rewrapped, IReadOnlyList<string> Failures)
{
    /// <summary>Wrapped DEKs still under a KEK other than the current one. Zero means the previous KEKs may be retired.</summary>
    public int Remaining => DryRun ? KeysOnOtherKek : KeysOnOtherKek - Rewrapped;
}

/// <summary>What a DEK rotation did for one tenant.</summary>
internal sealed record DekRotationReport(
    Guid Tenant, int NewVersion, bool CreatedVersion, bool ColumnEncryptionAvailable, IReadOnlyList<ColumnReencryptProgress> Columns, int Passes)
{
    public long Remaining => Columns.Sum(c => c.Remaining);

    public long Failed => Columns.Sum(c => c.Failed);
}

/// <summary>What a crypto-shred (or its dry run) did for one tenant.</summary>
internal sealed record CryptoShredReport(
    Guid Tenant, bool Executed, string ConfirmationToken, int KeyVersionsDestroyed, bool ColumnEncryptionOn, bool BlindFingerprintOn, TenantErasureResult? Erasure, IReadOnlyList<string> Warnings);

/// <summary>Why a key operation was not performed.</summary>
internal sealed class KeyOperationRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// Operator key lifecycle (ADR 0023 P6): KEK rotation, DEK rotation with online re-encryption, and crypto-shred. Every mutation is audited
/// (the audit rows carry no tenant id, because tenant erasure removes a tenant's audit rows and the record of a shred must outlive it; the
/// tenant is named in the target text by its pseudonymous ledger id). Nothing here runs by itself: each operation is a one-shot command.
/// </summary>
internal sealed class KeyLifecycle(
    DirectoryDb directory,
    TenantKeyManager keys,
    IKeyProvider provider,
    ITenantKeyStore store,
    ILedgerTenantIdDeriver deriver,
    ColumnEncryptionBackfill? backfill,
    ITenantErasure erasure,
    IAuditLog? audit,
    TimeProvider clock,
    bool columnEncryptionOn,
    bool blindFingerprintOn)
{
    public const string ConfirmationPrefix = "shred-";
    private const int MaxReencryptPasses = 5;

    /// <summary>The token the operator must pass back to execute a crypto-shred: tied to the tenant, so a token copied from another command line is useless.</summary>
    public static string ConfirmationTokenFor(Guid ledgerTenantId) => ConfirmationPrefix + ledgerTenantId.ToString("N")[..12];

    /// <summary>Accepts a ledger tenant id or a directory <c>tenant_ref</c> and returns the ledger tenant id.</summary>
    public async Task<Guid> ResolveTenantAsync(Guid given, CancellationToken ct)
    {
        await using var db = directory.Create();
        var record = await db.Set<DirectoryTenantRecord>().AsNoTracking().FirstOrDefaultAsync(t => t.TenantRef == given, ct);
        return record is null ? given : LedgerIdentity.Current(record, deriver);
    }

    /// <summary>Rewraps every tenant's DEKs under the provider's current KEK. Previous KEKs still unwrap; a key that cannot be unwrapped is reported and left alone.</summary>
    public async Task<KekRotationReport> RotateKekAsync(bool dryRun, CancellationToken ct)
    {
        List<DirectoryTenantKeyRecord> rows;
        await using (var db = directory.Create())
        {
            rows = await db.TenantKeys.AsNoTracking().ToListAsync(ct);
        }

        var current = provider.CurrentKekId;
        var stale = rows.Where(r => !string.Equals(r.KekId, current, StringComparison.Ordinal)).ToList();
        var rewrapped = 0;
        var failures = new List<string>();
        if (!dryRun)
        {
            foreach (var tenant in stale.Select(r => r.LedgerTenantId).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    rewrapped += keys.Rewrap(tenant);
                }
                catch (CryptographicException ex)
                {
                    failures.Add($"{tenant:D}: {ex.Message}");
                }
            }

            await RecordAsync("key.kek-rotate", $"kek={current} tenants={stale.Select(r => r.LedgerTenantId).Distinct().Count()} rewrapped={rewrapped} failed={failures.Count}", ct);
        }

        return new KekRotationReport(dryRun, current, rows.Select(r => r.LedgerTenantId).Distinct().Count(), rows.Count, stale.Count, rewrapped, failures);
    }

    /// <summary>
    /// Creates a new DEK version for the tenant and re-encrypts its encrypted columns under it, online. <paramref name="resume"/> skips
    /// creating a version and only finishes re-encrypting under the newest one (a running process keeps writing under the old version for up
    /// to the DEK cache TTL, so a second pass after that finds the stragglers).
    /// </summary>
    public async Task<DekRotationReport> RotateDekAsync(Guid tenant, bool resume, bool dryRun, int batchSize, CancellationToken ct)
    {
        var existing = store.GetKeys(tenant);
        if (existing.Count == 0)
        {
            throw new KeyOperationRefusedException("The tenant has no data key yet (nothing was ever encrypted for it), so there is nothing to rotate.");
        }

        var created = false;
        int version;
        if (resume || dryRun)
        {
            version = existing.Max(r => r.Version);
        }
        else
        {
            version = keys.RotateDek(tenant);
            keys.Forget(tenant);
            created = true;
            await RecordAsync("key.dek-rotate", $"tenant={tenant:D} version={version}", ct);
        }

        if (backfill is null)
        {
            return new DekRotationReport(tenant, version, created, false, [], 0);
        }

        IReadOnlyList<ColumnReencryptProgress> progress = [];
        var passes = 0;
        while (passes < MaxReencryptPasses)
        {
            passes++;
            progress = await backfill.ReencryptAsync(tenant, version, dryRun, batchSize, ct);
            if (dryRun || progress.All(c => c.Skipped == 0 && (c.Remaining == 0 || c.Remaining == c.Failed)))
            {
                break;
            }
        }

        if (!dryRun)
        {
            await RecordAsync("key.dek-reencrypt", $"tenant={tenant:D} version={version} rewritten={progress.Sum(c => c.Rewritten)} remaining={progress.Sum(c => c.Remaining)} failed={progress.Sum(c => c.Failed)}", ct);
        }

        return new DekRotationReport(tenant, version, created, true, progress, passes);
    }

    /// <summary>
    /// Crypto-shred: after the matching confirmation token, destroys every DEK of the tenant in the directory store (the blind-index root is the
    /// oldest DEK, so it goes too) so ciphertext that survives anywhere, backups included, can never be opened, then erases the tenant's rows on its
    /// own shard through <see cref="ITenantErasure"/>. Without the token nothing is changed and the report carries the token to pass. Idempotent:
    /// re-running after a failed erase finds no keys and finishes the erase.
    /// </summary>
    public async Task<CryptoShredReport> CryptoShredAsync(Guid tenant, string? confirmation, CancellationToken ct)
    {
        var token = ConfirmationTokenFor(tenant);
        if (erasure.RefusalFor(tenant) is { } refusal)
        {
            throw new KeyOperationRefusedException(refusal);
        }

        if (store is not ITenantKeyDestroyer destroyer)
        {
            throw new KeyOperationRefusedException("The configured key store cannot destroy keys.");
        }

        var warnings = new List<string>();
        if (!columnEncryptionOn)
        {
            warnings.Add("TenantProtection:ColumnEncryption is off: rows, snapshots and backups hold PLAINTEXT, so destroying the keys makes nothing unreadable. The erase still removes the live rows, but copies in existing backups stay readable.");
        }

        if (blindFingerprintOn)
        {
            warnings.Add("Blind fingerprints are on: the tenant's blind-index key is destroyed with its DEKs, so fingerprints in backups can no longer be recomputed or joined (restored rows can never be matched against a re-import).");
        }

        var versions = store.GetKeys(tenant).Count;
        if (!string.Equals(confirmation, token, StringComparison.Ordinal))
        {
            return new CryptoShredReport(tenant, false, token, versions, columnEncryptionOn, blindFingerprintOn, null, warnings);
        }

        await RecordAsync("tenant.crypto-shred.begin", $"tenant={tenant:D} keyVersions={versions}", ct);
        var destroyed = destroyer.DeleteKeys(tenant);
        keys.Forget(tenant);
        await RecordAsync("tenant.crypto-shred.keys-destroyed", $"tenant={tenant:D} keyVersions={destroyed}", ct);

        var result = await erasure.EraseAsync(tenant, ct);
        await RecordAsync("tenant.crypto-shred.complete", $"tenant={tenant:D} keyVersions={destroyed} rows={result.TotalRows} files={result.FilesDeleted}", ct);
        warnings.Add($"Other running processes may keep this tenant's DEKs in memory for up to {keys.CacheTtl.TotalMinutes:0.#} minutes (TenantEncryption:DekCacheTtl); restart them to cut that window to zero.");
        return new CryptoShredReport(tenant, true, token, destroyed, columnEncryptionOn, blindFingerprintOn, result, warnings);
    }

    /// <summary>
    /// Escrow read-back (issue #338 a): proves <paramref name="escrowKey"/> by unwrapping every directory data key with a provider built from that key alone.
    /// Read-only apart from one audit row (<c>key.kek-escrow-verify</c>, with key ids and counts, never key material).
    /// </summary>
    public async Task<KekEscrowReport> VerifyEscrowAsync(byte[] escrowKey, CancellationToken ct)
    {
        List<DirectoryTenantKeyRecord> rows;
        await using (var db = directory.Create())
        {
            rows = await db.TenantKeys.AsNoTracking().ToListAsync(ct);
        }

        var report = KekEscrow.Check(escrowKey, provider.CurrentKekId, rows.Select(r => new WrappedDekRow(r.LedgerTenantId, r.Version, r.KekId, r.WrappedBlob)));
        await RecordAsync("key.kek-escrow-verify", $"escrow={report.EscrowKekId} current={report.CurrentKekId} keys={report.KeysTotal} unwrapped={report.Unwrapped} otherKek={report.OnOtherKek} failed={report.Failures.Count} proven={report.Proven}", ct);
        return report;
    }

    private async Task RecordAsync(string action, string detail, CancellationToken ct)
    {
        if (audit is not null)
        {
            await audit.AppendAsync(new AuditEvent(action, "operator-cli", null, detail, null, null, null, clock.GetUtcNow()), ct);
        }
    }
}

internal static class KeyLifecycleRegistration
{
    /// <summary>Registers the operator key lifecycle. Needs the envelope cipher and the tenant directory (both flags on); registers nothing otherwise, so the commands report "not enabled".</summary>
    public static IServiceCollection AddKeyLifecycle(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("TenantEncryption:Enabled") || !configuration.GetValue<bool>(TenantDirectorySettings.FlagKey))
        {
            return services;
        }

        services.AddScoped(sp => new KeyLifecycle(
            sp.GetRequiredService<DirectoryDb>(),
            sp.GetRequiredService<TenantKeyManager>(),
            sp.GetRequiredService<IKeyProvider>(),
            sp.GetRequiredService<ITenantKeyStore>(),
            sp.GetRequiredService<ILedgerTenantIdDeriver>(),
            sp.GetService<ColumnEncryptionBackfill>(),
            sp.GetRequiredService<ITenantErasure>(),
            sp.GetService<IAuditLog>(),
            sp.GetRequiredService<TimeProvider>(),
            ColumnEncryptionSettings.From(configuration).Enabled,
            BlindFingerprintSettings.From(configuration).Mode != BlindFingerprintMode.Off));
        return services;
    }
}
