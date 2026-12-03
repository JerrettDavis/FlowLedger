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
/// otherwise). Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class ColumnEncryptionCommand
{
    public const string BackfillFlag = "--column-encryption-backfill";
    public const string VerifyFlag = "--column-encryption-verify";

    public static async Task<int> RunAsync(string[] args)
    {
        var backfill = args.Contains(BackfillFlag);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            var service = host.Services.GetService<ColumnEncryptionBackfill>();
            if (service is null)
            {
                Console.Error.WriteLine("Column encryption is not enabled: set TenantProtection:ColumnEncryption=true (and TenantEncryption:Enabled, the KEK and the tenant directory).");
                return 2;
            }

            var tenant = Guid.TryParse(ValueOf(args, "--tenant"), out var t) ? t : (Guid?)null;
            var dryRun = args.Contains("--dry-run");
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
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
            var report = await service.VerifyAsync(sample, tenant);
            foreach (var r in report)
            {
                Console.WriteLine($"{r.Table}.{r.Column}: {r.Envelopes} encrypted, {r.Found} plaintext remaining, sampled {r.Sampled}, failed {r.Failed}.");
            }

            if (report.Any(r => r.Failed > 0))
            {
                return 1;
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

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
