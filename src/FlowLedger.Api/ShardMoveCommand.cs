using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// ADR 0023 P5 one-shot operator command (no web server): <c>--shard-move &lt;tenantRef&gt; &lt;targetShard&gt; [--dry-run] [--fence-wait-seconds N]</c>.
/// <c>&lt;tenantRef&gt;</c> is the directory tenant_ref (the ledger tenant id is accepted too). The protocol (fence, copy, verify, flip, purge) is in
/// <see cref="ShardMover"/> and docs/adr/0023-p5-shard-move-addendum.md. Re-run the same command to resume an interrupted move. Exit codes: 0 done,
/// 1 failure, 2 sharding or the directory is off, 3 aborted and rolled back (verification mismatch, or a write got through the fence), 4 refused (nothing changed).
/// Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class ShardMoveCommand
{
    public const string Flag = "--shard-move";

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            var at = Array.IndexOf(args, Flag);
            if (at < 0 || at + 2 >= args.Length || !Guid.TryParse(args[at + 1], out var tenant) || args[at + 2].StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Usage: --shard-move <tenantRef> <targetShard> [--dry-run] [--fence-wait-seconds N]");
                return 4;
            }

            var target = args[at + 2];
            var dryRun = args.Contains("--dry-run");
            TimeSpan? fenceWait = int.TryParse(ValueOf(args, "--fence-wait-seconds"), System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 ? TimeSpan.FromSeconds(seconds) : null;

            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            var shards = host.Services.GetRequiredService<LedgerShards>();
            var directory = host.Services.GetService<DirectoryDb>();
            var deriver = host.Services.GetService<ILedgerTenantIdDeriver>();
            if (!shards.Enabled || directory is null || deriver is null)
            {
                Console.Error.WriteLine("Sharding is not enabled: set TenantProtection:Sharding=true, TenantProtection:Directory=true and the shard connection strings.");
                return 2;
            }

            var ttl = int.TryParse(builder.Configuration["TenantProtection:ShardCacheSeconds"], System.Globalization.CultureInfo.InvariantCulture, out var cache) && cache >= 0
                ? TimeSpan.FromSeconds(cache)
                : DirectoryTenantShardResolver.DefaultTtl;
            var mover = new ShardMover(
                shards, host.Services.GetRequiredService<ITenantShardResolver>(), directory, deriver, host.Services.GetService<IAuditLog>(),
                host.Services.GetRequiredService<TimeProvider>(), ttl + TimeSpan.FromSeconds(2));

            var report = await mover.MoveAsync(tenant, target, dryRun, fenceWait, null, CancellationToken.None);
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            Console.WriteLine(report.Detail);
            if (report.Resumed)
            {
                Console.WriteLine("(resumed an interrupted move)");
            }

            foreach (var (table, rows) in report.Rows.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"  {table}: {rows}");
            }

            return report.Outcome is ShardMoveOutcome.AbortedVerifyMismatch or ShardMoveOutcome.AbortedWritesDuringFence ? 3 : 0;
#pragma warning restore RS0030
        }
        catch (ShardMoveRefusedException ex)
        {
            Console.Error.WriteLine($"Refused (nothing was changed): {ex.Message}");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Shard move failed: {ex.Message} The tenant stays fenced if the failure came after the fence; re-run the same command to resume.");
            return 1;
        }
    }

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
