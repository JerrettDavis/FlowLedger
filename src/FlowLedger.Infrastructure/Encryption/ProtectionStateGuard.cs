using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Persistence.Rls;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>What the startup guard does when a protection flag is off but protected data exists.</summary>
internal enum CiphertextGuardMode
{
    /// <summary>Default. The host refuses to start: serving ciphertext as names and writing plaintext next to it is worse than being down.</summary>
    FailClosed = 0,

    /// <summary>The host starts, logs at Error, and reports <c>protection-state</c> Degraded on <c>/ready</c>. Use it only to run diagnostics or the rollback command.</summary>
    Warn = 1,

    /// <summary>No check.</summary>
    Off = 2,
}

/// <summary>Outcome of the guard, read by the readiness check.</summary>
internal sealed class ProtectionState
{
    private volatile string[] _findings = [];

    public IReadOnlyList<string> Findings => _findings;

    public void Set(IEnumerable<string> findings) => _findings = [.. findings];
}

/// <summary>
/// ADR 0023 P4 safety net for the rollback. Switching <c>TenantProtection:ColumnEncryption</c> or <c>BlindFingerprint</c> off while the database still
/// holds ciphertext (<c>e1:</c> envelopes in a catalog column) or blind fingerprints (<c>b1:</c>, <c>b1p:</c>) makes the application read envelopes as text
/// and write plaintext next to them, and makes dedupe miss every blind row. The check is one <c>EXISTS</c> per column over an RLS-unscoped
/// connection; it runs only for the flags that are off, so a deployment that never enabled protection pays nothing but a handful of cheap indexless scans
/// at start (each stops at the first hit, and a clean table is read once). It cannot be turned into a startup failure by an unreachable database: an
/// inconclusive check logs a warning and lets the host start (the readiness check still gates traffic).
/// </summary>
internal static class ProtectionStateGuard
{
    public const string ModeKey = "TenantProtection:CiphertextGuard";

    public static CiphertextGuardMode ModeOf(IConfiguration configuration) =>
        Enum.TryParse<CiphertextGuardMode>(configuration[ModeKey], ignoreCase: true, out var mode) ? mode : CiphertextGuardMode.FailClosed;

    /// <summary>One line per column that holds protected data although its feature flag is off. Empty when everything is consistent.</summary>
    public static Task<IReadOnlyList<string>> FindAsync(NpgsqlDataSource dataSource, bool columnEncryptionOn, BlindFingerprintMode fingerprint, CancellationToken ct) =>
        FindAsync(dataSource, columnEncryptionOn ? EncryptedColumnGroups.Core : EncryptedColumnGroups.None, fingerprint, ct);

    /// <summary>
    /// <paramref name="active"/> is the set of catalog groups whose flag is on. A column of a group that is off must hold no envelope; with the text group on,
    /// no clear transaction fingerprint may remain (it would carry the description the envelope hides).
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindAsync(NpgsqlDataSource dataSource, EncryptedColumnGroups active, BlindFingerprintMode fingerprint, CancellationToken ct)
    {
        var findings = new List<string>();
        var textOn = (active & EncryptedColumnGroups.TransactionText) != EncryptedColumnGroups.None;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await RlsSession.UnscopeAsync(conn, "protection-state-guard", ct);

        foreach (var table in EncryptedColumnCatalog.All.Where(c => (c.Group & active) == EncryptedColumnGroups.None).GroupBy(c => c.Table))
        {
            // One scan per table (all its columns OR-ed, stopping at the first hit): a default startup with every flag off must stay cheap on the big
            // tables. Only a table that holds an envelope is asked again, column by column, to name the findings.
            var columns = table.ToList();
            if (!await ExistsAnyAsync(conn, table.Key, columns.Select(c => c.Column).ToList(), ColumnEncryptionBackfill.EnvelopeRegex, ct))
            {
                continue;
            }

            foreach (var c in columns)
            {
                if (await ExistsAsync(conn, c.Table, c.Column, ColumnEncryptionBackfill.EnvelopeRegex, ct))
                {
                    var flag = c.Group switch
                    {
                        EncryptedColumnGroups.TransactionText => ColumnEncryptionSettings.TransactionTextKey,
                        EncryptedColumnGroups.OwnedText => ColumnEncryptionSettings.OwnedTextKey,
                        _ => ColumnEncryptionSettings.FlagKey,
                    };
                    findings.Add($"{c.Table}.{c.Column} holds encrypted values but {flag} is off. Run --column-encryption-decrypt-all until it reports 0 remaining, or set the flag back on.");
                }
            }
        }

        if (textOn)
        {
            foreach (var table in new[] { "transactions", "merged_transactions" })
            {
                await using var clear = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM \"{table}\" WHERE fingerprint IS NOT NULL AND fingerprint !~ @p)", conn) { CommandTimeout = 30 };
                clear.Parameters.AddWithValue("p", BlindFingerprint.StoredPattern);
                if ((bool)(await clear.ExecuteScalarAsync(ct) ?? false))
                {
                    findings.Add($"{table}.fingerprint still holds clear fingerprints (account|date|amount|DESCRIPTION) while {ColumnEncryptionSettings.TransactionTextKey} is on, so the description is readable from it. Run --fingerprint-backfill until --fingerprint-verify --require-complete exits 0.");
                }
            }
        }

        if (fingerprint == BlindFingerprintMode.Off)
        {
            foreach (var table in new[] { "transactions", "merged_transactions" })
            {
                if (await ExistsAsync(conn, table, "fingerprint", BlindFingerprint.StoredPattern, ct))
                {
                    findings.Add($"{table}.fingerprint holds blind (hashed) fingerprints but {BlindFingerprintSettings.ReadKey} and {BlindFingerprintSettings.FlagKey} are off, so dedupe would miss them. Set {BlindFingerprintSettings.ReadKey} (or {BlindFingerprintSettings.FlagKey}) back on.");
                }
            }
        }

        return findings;
    }

    /// <summary>
    /// <paramref name="pattern"/> is a regex for the full stored shape, not a prefix: a free-text column (an asset note, a match text) that merely
    /// starts with "e1:" must not stop a host that never enabled protection.
    /// </summary>
    private static async Task<bool> ExistsAnyAsync(NpgsqlConnection conn, string table, IReadOnlyList<string> columns, string pattern, CancellationToken ct)
    {
        var any = string.Join(" OR ", columns.Select(c => $"\"{c}\" ~ @p"));
        await using var cmd = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM \"{table}\" WHERE {any})", conn)
        {
            CommandTimeout = 30,
        };
        cmd.Parameters.AddWithValue("p", pattern);
        return (bool)(await cmd.ExecuteScalarAsync(ct) ?? false);
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection conn, string table, string column, string pattern, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM \"{table}\" WHERE \"{column}\" ~ @p)", conn)
        {
            CommandTimeout = 30,
        };
        cmd.Parameters.AddWithValue("p", pattern);
        return (bool)(await cmd.ExecuteScalarAsync(ct) ?? false);
    }
}

/// <summary>Runs <see cref="ProtectionStateGuard"/> at startup (registered after the migration service, so the schema exists).</summary>
internal sealed partial class ProtectionStateGuardService(IServiceProvider services, IConfiguration configuration, ProtectionState state, ILogger<ProtectionStateGuardService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var mode = ProtectionStateGuard.ModeOf(configuration);
        if (mode == CiphertextGuardMode.Off)
        {
            return;
        }

        var dataSource = services.GetService<NpgsqlDataSource>();
        if (dataSource is null)
        {
            return;
        }

        IReadOnlyList<string> findings;
        try
        {
            var columnsOn = ColumnEncryptionSettings.From(configuration).Groups;
            var fingerprint = BlindFingerprintSettings.From(configuration).Mode;
            var shards = services.GetService<FlowLedger.Infrastructure.Sharding.LedgerShards>();
            if (shards is { Enabled: true })
            {
                // ADR 0023 P5: protected data may sit on any shard, so every shard is checked and each finding names its shard.
                var all = new List<string>();
                foreach (var name in shards.Names)
                {
                    all.AddRange((await ProtectionStateGuard.FindAsync(shards.DataSource(name), columnsOn, fingerprint, cancellationToken)).Select(f => $"[shard {name}] {f}"));
                }

                findings = all;
            }
            else
            {
                findings = await ProtectionStateGuard.FindAsync(dataSource, columnsOn, fingerprint, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogInconclusive(logger, ex.Message);
            return;
        }

        state.Set(findings);
        foreach (var finding in findings)
        {
            LogFinding(logger, finding);
        }

        if (findings.Count > 0 && mode == CiphertextGuardMode.FailClosed)
        {
            throw new InvalidOperationException(
                "Protected data exists while its feature flag is off, so the host refuses to start (" + string.Join(" ", findings) + ") "
                + $"Fix the flags, or set {ProtectionStateGuard.ModeKey}=Warn to start anyway while you run the rollback command.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Error, Message = "Protection state inconsistent: {Finding}")]
    private static partial void LogFinding(ILogger logger, string finding);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The protection-state startup check could not run ({Reason}); continuing.")]
    private static partial void LogInconclusive(ILogger logger, string reason);
}

/// <summary>Readiness: Degraded while the startup guard (in Warn mode) found protected data behind a switched-off flag.</summary>
internal sealed class ProtectionStateHealthCheck(ProtectionState state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(state.Findings.Count == 0
            ? HealthCheckResult.Healthy("No protected data behind a disabled flag.")
            : HealthCheckResult.Degraded(string.Join(" ", state.Findings)));
}

internal static class ProtectionStateRegistration
{
    /// <summary>Registers the guard hosted service and readiness check. Call after the migration service so the schema exists first.</summary>
    public static IServiceCollection AddProtectionStateGuard(this IServiceCollection services)
    {
        services.AddSingleton<ProtectionState>();
        services.AddHostedService<ProtectionStateGuardService>();
        services.AddHealthChecks().AddCheck<ProtectionStateHealthCheck>("protection-state", failureStatus: null, tags: ["ready"]);
        return services;
    }
}
