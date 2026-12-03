using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api;

/// <summary>
/// ADR 0023 P6 one-shot operator commands (no web server). Exit codes: 0 ok, 1 failure, 2 not enabled (needs <c>TenantEncryption:Enabled</c> and
/// <c>TenantProtection:Directory</c>), 3 work remains or a key could not be processed, 4 crypto-shred not executed (missing or wrong token).
/// <list type="bullet">
/// <item><c>--key-rotate-kek [--dry-run]</c>: rewraps every tenant's DEKs under the current KEK (set the new KEK as <c>TenantEncryption:Kek</c> and the old
/// one in <c>KekPrevious</c> first). Previous KEKs still unwrap. Exits 3 while any DEK is still on another KEK; only then may the old KEK be retired.</item>
/// <item><c>--key-rotate-dek &lt;tenant&gt; [--resume] [--dry-run] [--batch N]</c>: new DEK version, then online re-encryption of the tenant's encrypted columns
/// on every shard. <c>--resume</c> only finishes re-encrypting under the newest version. Exits 3 while envelopes remain on an older version.</item>
/// <item><c>--tenant-crypto-shred &lt;tenant&gt; [--confirm &lt;token&gt;]</c>: without the token it changes nothing and prints it; with it, destroys the
/// tenant's DEKs and blind-index root, then erases its rows on its own shard. Irreversible.</item>
/// </list>
/// <c>&lt;tenant&gt;</c> is the ledger tenant id or the directory <c>tenant_ref</c>. Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class KeyLifecycleCommand
{
    public const string RotateKekFlag = "--key-rotate-kek";
    public const string RotateDekFlag = "--key-rotate-dek";
    public const string ShredFlag = "--tenant-crypto-shred";

    public static bool Handles(string[] args) => args.Contains(RotateKekFlag) || args.Contains(RotateDekFlag) || args.Contains(ShredFlag);

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);

        try
        {
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            await using var scope = host.Services.CreateAsyncScope();
            var lifecycle = scope.ServiceProvider.GetService<KeyLifecycle>();
            if (lifecycle is null)
            {
                Console.Error.WriteLine("Key lifecycle is not enabled: set TenantEncryption:Enabled=true (with the KEK) and TenantProtection:Directory=true (with the directory store).");
                return 2;
            }

            var dryRun = args.Contains("--dry-run");
#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
            if (args.Contains(RotateKekFlag))
            {
                var report = await lifecycle.RotateKekAsync(dryRun, CancellationToken.None);
                Console.WriteLine(dryRun ? "DRY RUN (nothing was written)" : "KEK rotation finished.");
                Console.WriteLine($"Current KEK id {report.CurrentKekId}. {report.Tenants} tenant(s), {report.KeysTotal} data key(s); {report.KeysOnOtherKek} on another KEK; {(dryRun ? "would rewrap" : "rewrapped")} {(dryRun ? report.KeysOnOtherKek : report.Rewrapped)}.");
                foreach (var failure in report.Failures)
                {
                    Console.WriteLine($"FAILED to unwrap: {failure} (is the previous KEK in TenantEncryption:KekPrevious?)");
                }

                if (dryRun)
                {
                    return 0;
                }

                if (report.Remaining > 0 || report.Failures.Count > 0)
                {
                    Console.WriteLine($"{report.Remaining} data key(s) are still on another KEK: do not retire the previous KEK yet.");
                    return 3;
                }

                Console.WriteLine("Every data key is on the current KEK; the previous KEKs may be retired once your KEK escrow holds the current one.");
                return 0;
            }

            var tenant = await lifecycle.ResolveTenantAsync(TenantArgument(args, args.Contains(RotateDekFlag) ? RotateDekFlag : ShredFlag), CancellationToken.None);
            if (args.Contains(RotateDekFlag))
            {
                var size = int.TryParse(ValueOf(args, "--batch"), System.Globalization.CultureInfo.InvariantCulture, out var b) && b > 0 ? b : 500;
                var report = await lifecycle.RotateDekAsync(tenant, args.Contains("--resume"), dryRun, size, CancellationToken.None);
                Console.WriteLine(dryRun ? "DRY RUN (nothing was written)" : report.CreatedVersion ? $"Created data key version {report.NewVersion}." : $"Re-encrypting under data key version {report.NewVersion}.");
                if (!report.ColumnEncryptionAvailable)
                {
                    Console.WriteLine("Column encryption is not available on this host: nothing to re-encrypt.");
                }

                foreach (var c in report.Columns)
                {
                    Console.WriteLine($"{c.Table}.{c.Column}: older-version envelopes {c.Found}, {(dryRun ? "would rewrite" : "rewritten")} {(dryRun ? c.Found : c.Rewritten)}, changed meanwhile {c.Skipped}, failed to authenticate {c.Failed}, still on an older version {c.Remaining}.");
                }

                if (!dryRun && report.Remaining > 0)
                {
                    Console.WriteLine("Envelopes remain on older versions. Running processes keep writing under the previous version until their DEK cache lapses (TenantEncryption:DekCacheTtl): run again with --resume after that.");
                    return 3;
                }

                return 0;
            }

            var shred = await lifecycle.CryptoShredAsync(tenant, ValueOf(args, "--confirm"), CancellationToken.None);
            foreach (var warning in shred.Warnings)
            {
                Console.WriteLine("WARNING: " + warning);
            }

            if (!shred.Executed)
            {
                Console.WriteLine($"Nothing was changed. Tenant {tenant:D} has {shred.KeyVersionsDestroyed} data key version(s) that WOULD be destroyed (irreversibly), then its rows erased.");
                Console.WriteLine($"To proceed run again with: --confirm {shred.ConfirmationToken}");
                return 4;
            }

            Console.WriteLine($"Crypto-shred complete: {shred.KeyVersionsDestroyed} data key version(s) destroyed; {shred.Erasure!.TotalRows} row(s) and {shred.Erasure.FilesDeleted} file(s) erased.");
            return 0;
#pragma warning restore RS0030
        }
        catch (KeyOperationRefusedException ex)
        {
            Console.Error.WriteLine($"Refused: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Key lifecycle command failed: {ex.Message}");
            return 1;
        }
    }

    private static Guid TenantArgument(string[] args, string flag) =>
        Guid.TryParse(ValueOf(args, flag), out var id) ? id : throw new KeyOperationRefusedException($"{flag} needs a tenant id (a GUID).");

    private static string? ValueOf(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
