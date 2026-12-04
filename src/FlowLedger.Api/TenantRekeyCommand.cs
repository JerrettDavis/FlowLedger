using System.Globalization;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// Issue #315 one-shot operator command (no web server): <c>--tenant-rekey &lt;tenant_ref&gt; [--rollback] [--dry-run] [--offline] [--allow-unreadable-secrets] [--artifact-dir D] [--snapshot-dir D] [--fence-wait-seconds N]</c>.
/// Re-keys one tenant's ledger id from its legacy id to the HMAC derivation of its directory <c>tenant_ref</c>, or rolls it back. The protocol is in
/// <see cref="TenantRekeyer"/> and docs/adr/0023-p7-ledger-rekey-addendum.md; re-run the same command to resume an interrupted run. A real run needs
/// <c>TenantProtection:LedgerRekey=true</c> (default false) on top of the directory; <c>--dry-run</c> does not. Exit codes: 0 done, 1 failure (the tenant stays
/// fenced when it came after the fence: re-run), 2 directory or flag off, 3 aborted and rolled back (verification mismatch), 4 refused (nothing changed).
/// Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class TenantRekeyCommand
{
    public const string Flag = "--tenant-rekey";
    public const string FlagKey = "TenantProtection:LedgerRekey";

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            var at = Array.IndexOf(args, Flag);
            if (at < 0 || at + 1 >= args.Length || !Guid.TryParse(args[at + 1], out var tenant))
            {
                Console.Error.WriteLine("Usage: --tenant-rekey <tenant_ref> [--rollback] [--dry-run] [--offline] [--allow-unreadable-secrets] [--artifact-dir D] [--snapshot-dir D] [--fence-wait-seconds N]");
                return 4;
            }

            var dryRun = args.Contains("--dry-run");
            var direction = args.Contains("--rollback") ? RekeyDirection.Back : RekeyDirection.Forward;
            TimeSpan? wait = int.TryParse(ValueOf(args, "--fence-wait-seconds"), CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 ? TimeSpan.FromSeconds(seconds) : null;
            var artifacts = ValueOf(args, "--artifact-dir") ?? Path.Combine(Environment.CurrentDirectory, "rekey-artifacts");

            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            await using var scope = host.Services.CreateAsyncScope();
            var rekeyer = scope.ServiceProvider.GetService<TenantRekeyer>();
            if (rekeyer is null)
            {
                Console.Error.WriteLine("The tenant directory is not enabled: set TenantProtection:Directory=true, ConnectionStrings:directory and the directory key.");
                return 2;
            }

            if (!dryRun && !builder.Configuration.GetValue<bool>(FlagKey))
            {
                Console.Error.WriteLine($"{FlagKey} is not true: a real re-key is disabled. Run with --dry-run to see what it would do.");
                return 2;
            }

            var options = new RekeyOptions(dryRun, args.Contains("--offline"), artifacts, ValueOf(args, "--snapshot-dir"), FenceWait: wait, AllowUnreadableSecrets: args.Contains("--allow-unreadable-secrets"));
            var report = await rekeyer.RunAsync(tenant, direction, options, null, CancellationToken.None);
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            Console.WriteLine(report.Detail);
            if (report.Resumed)
            {
                Console.WriteLine("(resumed an interrupted run)");
            }

            foreach (var (table, rows) in report.Rows.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"  {table}: {rows}");
            }

            if (report.Artifact is { } artifact)
            {
                Console.WriteLine($"Rollback artifact: {artifact}");
            }

            foreach (var warning in report.Warnings)
            {
                Console.WriteLine($"Note: {warning}");
            }

            return report.Outcome == RekeyOutcome.AbortedVerifyMismatch ? 3 : 0;
#pragma warning restore RS0030
        }
        catch (RekeyRefusedException ex)
        {
            Console.Error.WriteLine($"Refused (nothing was changed, or the tenant is fenced and resumable): {ex.Message}");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Re-key failed: {ex.Message} The tenant stays fenced if the failure came after the fence; re-run the same command to resume.");
            return 1;
        }
    }

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
