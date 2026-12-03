using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// ADR 0023 P4 follow-up one-shot commands (no web server). <c>--fingerprint-backfill [--dry-run] [--batch N] [--tenant GUID]</c> rewrites the clear
/// transaction fingerprints (and the merge tombstones) to the blind HMAC form: online, batched, idempotent, resumable, compare-and-swap per row;
/// <c>--dry-run</c> only counts and computes no hash. <c>--fingerprint-verify [--tenant GUID] [--require-complete]</c> counts clear and blind rows
/// and (with <c>--require-complete</c>) exits 3 while clear ones remain. Both need <c>TenantProtection:BlindFingerprint</c> or
/// <c>:BlindFingerprintRead</c> (exit 2 otherwise); run the backfill with <c>BlindFingerprint=true</c> on every instance so no new clear row appears.
/// Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class BlindFingerprintCommand
{
    public const string BackfillFlag = "--fingerprint-backfill";
    public const string VerifyFlag = "--fingerprint-verify";

    public static async Task<int> RunAsync(string[] args)
    {
        var backfill = args.Contains(BackfillFlag);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            var service = host.Services.GetService<BlindFingerprintBackfill>();
            if (service is null)
            {
                Console.Error.WriteLine("The blind fingerprint is not enabled: set TenantProtection:BlindFingerprint=true (or :BlindFingerprintRead=true) and TenantEncryption:Enabled, the KEK and the tenant directory.");
                return 2;
            }

            var tenant = Guid.TryParse(ValueOf(args, "--tenant"), out var t) ? t : (Guid?)null;
            var dryRun = args.Contains("--dry-run");
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            if (backfill)
            {
                var batch = int.TryParse(ValueOf(args, "--batch"), System.Globalization.CultureInfo.InvariantCulture, out var b) && b > 0 ? b : BlindFingerprintBackfill.DefaultBatchSize;
                var rows = await service.RunAsync(dryRun, batch, tenant);
                Console.WriteLine(dryRun ? "DRY RUN (nothing was written, no key was created)" : "Fingerprint backfill finished.");
                foreach (var r in rows)
                {
                    Console.WriteLine($"{r.Table}.fingerprint: clear rows {r.Found}, {(dryRun ? "would rewrite" : "rewritten")} {(dryRun ? r.Found : r.Rewritten)}, changed meanwhile {r.Skipped}, unique collisions {r.Collisions}.");
                }

                return rows.Any(r => r.Collisions > 0) ? 3 : 0;
            }

            var report = await service.VerifyAsync(tenant);
            foreach (var r in report)
            {
                Console.WriteLine($"{r.Table}.fingerprint: {r.Blind} blind, {r.Found} clear remaining.");
            }

            return args.Contains("--require-complete") && report.Any(r => r.Found > 0) ? 3 : 0;
#pragma warning restore RS0030
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fingerprint command failed: {ex.Message}");
            return 1;
        }
    }

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
