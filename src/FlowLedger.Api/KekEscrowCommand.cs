using FlowLedger.Infrastructure;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.SharedKernel;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Api;

/// <summary>
/// Issue #338 (a) one-shot KEK escrow command (no web server). Idempotent; nothing here prints key material.
/// <list type="bullet">
/// <item><c>--kek-escrow generate --escrow-file F</c>: writes a new KEK to F (created exclusively, mode 600 on Unix) and prints its id. When F already holds a key
/// it is left alone and its id is printed. Copy F to at least two independent places, then run <c>verify</c> against a copy.</item>
/// <item><c>--kek-escrow verify --escrow-file F</c>: the read-back. Exits 0 only when F's key is the KEK this host runs with and, with the directory store on, a provider
/// built from F alone unwraps every wrapped data key. Run it against the copy you fetched from escrow, not the file on the host.</item>
/// </list>
/// Exit codes: 0 ok, 1 failure, 2 not configured (no KEK on this host, or no escrow file), 3 not proven (id mismatch, data keys on another KEK, or an unwrap failed).
/// Prod is a user action: nothing here runs by itself.
/// </summary>
internal static class KekEscrowCommand
{
    public const string Flag = "--kek-escrow";

    public static async Task<int> RunAsync(string[] args)
    {
        var verb = ValueOf(args, Flag);
        var file = ValueOf(args, "--escrow-file");
        if (verb is not ("generate" or "verify") || string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("Usage: --kek-escrow generate|verify --escrow-file <path>");
            return 2;
        }

#pragma warning disable RS0030 // CLI command: its stdout is the result the operator reads, not a log
        try
        {
            if (verb == "generate")
            {
                var (id, created) = KekEscrow.Generate(file);
                Console.WriteLine(created
                    ? $"Generated a KEK into {file} (key id {id}). Copy that file to at least two independent places that survive the loss of this host and of the backups, then run: --kek-escrow verify --escrow-file <the copy>."
                    : $"{file} already holds a KEK (key id {id}); left untouched.");
                Console.WriteLine("Use it as TenantEncryption:KekFile (or TenantEncryption:Kek) and record the key id with each copy.");
                return 0;
            }

            var escrow = KekEscrow.ReadFirstKey(file);
            if (escrow is null)
            {
                Console.Error.WriteLine($"'{file}' holds no valid KEK (32 bytes, base64, one per line).");
                return 2;
            }

            var builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddScoped<ITenantContext>(_ => UnscopedTenantContext.Instance);
            builder.Services.AddInfrastructure(builder.Configuration);
            using var host = builder.Build();
            await using var scope = host.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider.GetService<IKeyProvider>();
            if (provider is null)
            {
                Console.Error.WriteLine("No KEK is configured on this host (set TenantEncryption:Enabled=true with TenantEncryption:Kek or :KekFile).");
                return 2;
            }

            var lifecycle = scope.ServiceProvider.GetService<KeyLifecycle>();
            var report = lifecycle is not null
                ? await lifecycle.VerifyEscrowAsync(escrow, CancellationToken.None)
                : KekEscrow.Check(escrow, provider.CurrentKekId, []);
            Console.WriteLine($"Escrow copy key id {report.EscrowKekId}; this host's KEK id {report.CurrentKekId}.");
            Console.WriteLine(lifecycle is null
                ? "Directory store is off: only the key id could be compared (no data keys to unwrap)."
                : $"{report.KeysTotal} data key(s): {report.Unwrapped} unwrapped by the escrow copy alone, {report.OnOtherKek} on another KEK, {report.Failures.Count} failed.");
            foreach (var failure in report.Failures)
            {
                Console.WriteLine($"FAILED to unwrap: {failure}");
            }

            if (!report.MatchesCurrentKek)
            {
                Console.WriteLine("NOT PROVEN: the escrow copy is not the KEK this host runs with. Do not rely on it.");
                return 3;
            }

            if (report.OnOtherKek > 0)
            {
                Console.WriteLine("NOT PROVEN: some data keys are wrapped by another KEK. Run --key-rotate-kek (previous KEK in TenantEncryption:KekPrevious) and escrow every KEK until it reports 0 remaining.");
                return 3;
            }

            if (report.Failures.Count > 0)
            {
                Console.WriteLine("NOT PROVEN: the key id matches but data keys did not unwrap.");
                return 3;
            }

            Console.WriteLine("PROVEN: the escrow copy unwraps the data keys on its own. Record this check in the setup wizard (Keys step, read-back).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"KEK escrow command failed: {ex.Message}");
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
