using System.Globalization;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// Issue #338 (c) guided cleanup of the ADR 0014 mirrored second tenant (one-shot, no web server). Three steps, each idempotent:
/// <list type="number">
/// <item><c>--duplicate-tenant-cleanup</c>: read-only. Lists every tenant (logins, data volume, household flag), compares the plaintext content of their transactions
/// and reports which tenants mirror each other, with a recommendation when the household tenant makes it unambiguous. Exit 0 when exactly one mirrored pair exists,
/// 3 when there is none or it is ambiguous (decide by hand).</item>
/// <item><c>--duplicate-tenant-cleanup --snapshot</c>: takes a verified snapshot and restore drill now (the same code as <c>backup-now</c>). Keep that dump.</item>
/// <item><c>--duplicate-tenant-cleanup --remove &lt;tenantId&gt; [--confirm &lt;token&gt;] [--max-backup-age-minutes N]</c>: without the token it changes nothing and prints it;
/// with it, and only when the tenant is part of a detected mirrored pair, is not the household tenant and a verified backup is recent, it erases the tenant (the same
/// code as <c>POST /api/data/tenants/{id}/offboard</c>) and re-checks that no transactions remain. Irreversible except from the snapshot.</item>
/// </list>
/// Exit codes: 0 ok, 1 failure, 2 not configured, 3 nothing or ambiguous, 4 refused (nothing was changed). Prod is a user action: nothing here runs by itself, and
/// it never chooses the tenant to remove for you.
/// </summary>
internal static class DuplicateTenantCleanupCommand
{
    public const string Flag = "--duplicate-tenant-cleanup";

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            await using var scope = host.Services.CreateAsyncScope();
            var cleanup = scope.ServiceProvider.GetService<DuplicateTenantCleanup>();
            if (cleanup is null)
            {
                Console.Error.WriteLine("The ledger connection is not configured (ConnectionStrings:flowledger).");
                return 2;
            }

            if (args.Contains("--snapshot"))
            {
                var run = await cleanup.SnapshotAsync(CancellationToken.None);
                Console.WriteLine(run.Ok && run.DrillOk == true
                    ? $"Verified snapshot taken ({run.SnapshotDir}); restore drill passed. Keep it until you are certain."
                    : $"Snapshot did not verify (ok={run.Ok}, drill={run.DrillOk}): {run.Error}");
                return run.Ok && run.DrillOk == true ? 0 : 1;
            }

            if (ValueOf(args, "--remove") is { } raw)
            {
                if (!Guid.TryParse(raw, out var tenant))
                {
                    Console.Error.WriteLine("--remove needs a tenant id (a GUID).");
                    return 4;
                }

                var age = int.TryParse(ValueOf(args, "--max-backup-age-minutes"), CultureInfo.InvariantCulture, out var m) && m > 0
                    ? TimeSpan.FromMinutes(m) : DuplicateTenantCleanup.DefaultMaxBackupAge;
                var outcome = await cleanup.RemoveAsync(tenant, ValueOf(args, "--confirm"), age, CancellationToken.None);
                if (!outcome.Executed)
                {
                    Console.WriteLine($"Nothing was changed. Tenant {tenant:D} is part of a mirrored pair and would be erased irreversibly (rows and files).");
                    Console.WriteLine($"Take a verified snapshot first (--duplicate-tenant-cleanup --snapshot), then run again with: --remove {tenant:D} --confirm {outcome.ConfirmationToken}");
                    return 4;
                }

                Console.WriteLine($"Tenant {tenant:D} erased: {outcome.Erasure!.TotalRows} row(s), {outcome.Erasure.FilesDeleted} file(s).");
                foreach (var (table, rows) in outcome.Erasure.RowsDeleted.OrderBy(r => r.Key, StringComparer.Ordinal).Where(r => r.Value > 0))
                {
                    Console.WriteLine($"  {table}: {rows}");
                }

                Console.WriteLine($"Verified: {outcome.TransactionsRemaining} transaction(s) remain for that tenant.");
                return outcome.TransactionsRemaining == 0 ? 0 : 1;
            }

            var report = await cleanup.DetectAsync(CancellationToken.None);
            foreach (var t in report.Tenants)
            {
                Console.WriteLine($"{t.Id:D}  {t.Status,-8} created {t.CreatedUtc:u}  logins {t.Logins} ({string.Join(", ", t.Emails)})  accounts {t.Accounts}  transactions {t.Transactions}{(t.IsHousehold ? "  HOUSEHOLD (cannot be removed)" : string.Empty)}");
            }

            foreach (var p in report.Pairs)
            {
                Console.WriteLine($"MIRROR  {p.TenantA:D} ({p.RowsA} rows) <-> {p.TenantB:D} ({p.RowsB} rows): {p.Matched} matching, {p.Coverage:P0} of the smaller tenant.");
            }

            Console.WriteLine(report.Reasoning);
            if (report.Recommended is { } rec)
            {
                Console.WriteLine($"Suggested removal: {rec:D}. This is a suggestion: confirm it is the tenant you do NOT use, then --snapshot, then --remove {rec:D}.");
            }

            return report.Pairs.Count == 1 ? 0 : 3;
        }
        catch (DuplicateCleanupRefusedException ex)
        {
            Console.Error.WriteLine($"Refused (nothing was changed): {ex.Message}");
            return 4;
        }
        catch (TenantErasureRefusedException ex)
        {
            Console.Error.WriteLine($"Refused (nothing was changed): {ex.Message}");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Duplicate tenant cleanup failed: {ex.Message}");
            return 1;
        }
#pragma warning restore RS0030
    }

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
