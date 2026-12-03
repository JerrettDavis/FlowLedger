using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// ADR 0023 P4 one-shot commands (no web server). <c>--column-encryption-backfill [--dry-run] [--batch N] [--tenant GUID]</c> encrypts the
/// existing plaintext of the catalog columns under each tenant's DEK: online (safe next to the running app), batched, idempotent,
/// resumable, compare-and-swap per row. <c>--dry-run</c> only counts and creates no key. <c>--column-encryption-verify [--sample N]
/// [--tenant GUID] [--require-complete]</c> decrypts a sample and counts the plaintext still left; it exits 1 when a sample fails to
/// decrypt, and (with <c>--require-complete</c>) 3 when plaintext remains. Both need <c>TenantProtection:ColumnEncryption=true</c> (exit 2
/// otherwise). <c>--column-encryption-decrypt-all [--dry-run] [--batch N] [--tenant GUID]</c> is the rollback: it rewrites every envelope as
/// plaintext with the same online, keyset, compare-and-swap, resumable mechanics, never creates a key, and exits 3 while ciphertext remains
/// (or any envelope failed to authenticate). It needs only <c>TenantEncryption:Enabled</c> (the key store and KEK), so it also works on a
/// host whose column flag was already switched off. <c>--column-encryption-verify --require-decrypted</c> exits 3 while any envelope remains.
/// <c>--group text|core</c> limits decrypt-all (and <c>--require-decrypted</c>) to the transaction text columns (issue #296) or to the others, for a rollback of
/// one flag only (<c>TransactionTextEncryptionWrite=false</c> first, then decrypt-all <c>--group text</c>, then the text flag off).
/// Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class ColumnEncryptionCommand
{
    public const string BackfillFlag = "--column-encryption-backfill";
    public const string VerifyFlag = "--column-encryption-verify";
    public const string DecryptAllFlag = "--column-encryption-decrypt-all";

    public static async Task<int> RunAsync(string[] args)
    {
        var backfill = args.Contains(BackfillFlag);
        var decryptAll = args.Contains(DecryptAllFlag);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            var service = host.Services.GetService<ColumnEncryptionBackfill>();
            if (service is null)
            {
                Console.Error.WriteLine(decryptAll
                    ? "The tenant envelope cipher is not enabled: set TenantEncryption:Enabled=true, the KEK and the tenant directory (decrypt-all needs the keys, not the column flag)."
                    : "Column encryption is not enabled: set TenantProtection:ColumnEncryption=true (and TenantEncryption:Enabled, the KEK and the tenant directory).");
                return 2;
            }

            if (!decryptAll && !FlowLedger.Infrastructure.Encryption.Columns.ColumnEncryptionRegistration.IsEnabled(builder.Configuration))
            {
                Console.Error.WriteLine("Column encryption is not enabled: set TenantProtection:ColumnEncryption=true for the backfill and verify commands.");
                return 2;
            }

            var tenant = Guid.TryParse(ValueOf(args, "--tenant"), out var t) ? t : (Guid?)null;
            var dryRun = args.Contains("--dry-run");
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            if (decryptAll)
            {
                var size = int.TryParse(ValueOf(args, "--batch"), System.Globalization.CultureInfo.InvariantCulture, out var db) && db > 0 ? db : ColumnEncryptionBackfill.DefaultBatchSize;
                var back = await service.DecryptAllAsync(dryRun, size, tenant, groups: GroupOf(args));
                Console.WriteLine(dryRun ? "DRY RUN (nothing was written, no key was created)" : "Decrypt-all finished.");
                foreach (var r in back)
                {
                    Console.WriteLine($"{r.Table}.{r.Column}: encrypted rows {r.Found}, {(dryRun ? "would decrypt" : "decrypted")} {(dryRun ? r.Found : r.Decrypted)}, changed meanwhile {r.Skipped}, failed to authenticate {r.Failed}, ciphertext remaining {r.Remaining}.");
                }

                if (dryRun)
                {
                    return 0;
                }

                if (back.Any(r => r.Failed > 0 || r.Remaining > 0))
                {
                    Console.WriteLine("Ciphertext remains: run decrypt-all again (rows changed meanwhile are picked up) and do not switch TenantProtection:ColumnEncryption off until it reports 0 remaining.");
                    return 3;
                }

                Console.WriteLine("No ciphertext remains in the catalog columns.");
                return 0;
            }

            if (backfill)
            {
                var batch = int.TryParse(ValueOf(args, "--batch"), System.Globalization.CultureInfo.InvariantCulture, out var b) && b > 0 ? b : ColumnEncryptionBackfill.DefaultBatchSize;
                var rows = await service.RunAsync(dryRun, batch, tenant);
                Console.WriteLine(dryRun ? "DRY RUN (nothing was written, no key was created)" : "Backfill finished.");
                foreach (var r in rows)
                {
                    Console.WriteLine($"{r.Table}.{r.Column}: plaintext rows {r.Found}, {(dryRun ? "would encrypt" : "encrypted")} {(dryRun ? r.Found : r.Encrypted)}, changed meanwhile {r.Skipped}.");
                }

                return 0;
            }

            var sample = int.TryParse(ValueOf(args, "--sample"), System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 ? s : ColumnEncryptionBackfill.DefaultSampleSize;
            var report = await service.VerifyAsync(sample, tenant, allColumns: args.Contains("--require-decrypted") && GroupOf(args) == EncryptedColumnGroups.All, groups: args.Contains("--require-decrypted") ? GroupOf(args) : null);
            foreach (var r in report)
            {
                Console.WriteLine($"{r.Table}.{r.Column}: {r.Envelopes} encrypted, {r.Found} plaintext remaining, sampled {r.Sampled}, failed {r.Failed}.");
            }

            if (report.Any(r => r.Failed > 0))
            {
                return 1;
            }

            if (args.Contains("--require-decrypted") && report.Any(r => r.Envelopes > 0))
            {
                return 3;
            }

            return args.Contains("--require-complete") && report.Any(r => r.Found > 0) ? 3 : 0;
#pragma warning restore RS0030
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Column encryption command failed: {ex.Message}");
            return 1;
        }
    }

    private static EncryptedColumnGroups GroupOf(string[] args) => ValueOf(args, "--group")?.ToLowerInvariant() switch
    {
        "text" => EncryptedColumnGroups.TransactionText,
        "owned" => EncryptedColumnGroups.OwnedText,
        "core" => EncryptedColumnGroups.Core,
        _ => EncryptedColumnGroups.All,
    };

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
