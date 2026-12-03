using FlowLedger.Application.Abstractions;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence.Rls;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>Rollout stage of the blind transaction fingerprint. The stages are ordered: every instance must reach one before any reaches the next.</summary>
internal enum BlindFingerprintMode
{
    /// <summary>Default. Fingerprints are the clear text they always were; no key is touched.</summary>
    Off = 0,

    /// <summary>Stage 1. New rows still store the clear fingerprint, but every lookup (import, sync, tombstones, pending settlement) matches both forms.</summary>
    ReadBoth = 1,

    /// <summary>Stage 2. New rows store the blind (HMAC) fingerprint; lookups still match both forms. Backfill converts the old rows.</summary>
    WriteBlind = 2,
}

/// <summary>
/// ADR 0023 P4 follow-up. <c>TenantProtection:BlindFingerprint</c> (default false) makes new transactions store
/// <c>b1:HMAC(tenant index key, fingerprint)</c> instead of the clear <c>account|date|amount|DESCRIPTION</c>, and implies reading both forms.
/// <c>TenantProtection:BlindFingerprintRead</c> (default false) is the earlier rollout stage: read both forms, still write the clear one.
/// </summary>
internal sealed record BlindFingerprintSettings(BlindFingerprintMode Mode)
{
    public const string FlagKey = "TenantProtection:BlindFingerprint";
    public const string ReadKey = "TenantProtection:BlindFingerprintRead";

    public static BlindFingerprintSettings From(IConfiguration configuration) => new(
        configuration.GetValue(FlagKey, false) ? BlindFingerprintMode.WriteBlind
        : configuration.GetValue(ReadKey, false) ? BlindFingerprintMode.ReadBoth
        : BlindFingerprintMode.Off);
}

/// <summary>
/// The keyed form of a transaction fingerprint. One key label (<c>transactions.fingerprint</c>) is used for <c>transactions</c> and
/// <c>merged_transactions</c> so a tombstone equals the row it was cut from. The hash is byte exact (<see cref="IBlindIndexer.ComputeExact"/>):
/// the clear fingerprint is already normalized, and provider ids are case sensitive.
/// </summary>
internal static class BlindFingerprint
{
    public const string KeyLabel = "transactions.fingerprint";

    /// <summary>Postgres regex for a stored blind fingerprint (<c>b1:</c> or <c>b1p:</c> and 64 hex digits).</summary>
    public const string StoredPattern = "^b1p?:[0-9a-f]{64}$";

    public static bool IsBlind(string value) =>
        value.StartsWith(TransactionFingerprint.BlindPrefix, StringComparison.Ordinal) || value.StartsWith(TransactionFingerprint.BlindProviderPrefix, StringComparison.Ordinal);

    /// <summary>Blind form of a clear fingerprint; a value that is already blind is returned as it is. Provider anchored values keep a distinct prefix.</summary>
    public static string Of(IBlindIndexer indexer, Guid tenantId, string clear)
    {
        if (IsBlind(clear))
        {
            return clear;
        }

        var prefix = clear.StartsWith("pid:", StringComparison.Ordinal) ? TransactionFingerprint.BlindProviderPrefix : TransactionFingerprint.BlindPrefix;
        return prefix + indexer.ComputeExact(tenantId, KeyLabel, clear);
    }
}

/// <summary><see cref="IFingerprintProtector"/> for the ReadBoth and WriteBlind stages.</summary>
internal sealed class BlindFingerprintProtector(IBlindIndexer indexer, BlindFingerprintMode mode) : IFingerprintProtector
{
    public string Stored(Guid tenantId, string rawFingerprint) =>
        mode == BlindFingerprintMode.WriteBlind ? BlindFingerprint.Of(indexer, tenantId, rawFingerprint) : rawFingerprint;

    public IReadOnlyList<string> Forms(Guid tenantId, string rawFingerprint)
    {
        if (BlindFingerprint.IsBlind(rawFingerprint))
        {
            return [rawFingerprint];
        }

        var blind = BlindFingerprint.Of(indexer, tenantId, rawFingerprint);
        return mode == BlindFingerprintMode.WriteBlind ? [blind, rawFingerprint] : [rawFingerprint, blind];
    }
}

internal static class BlindFingerprintRegistration
{
    /// <summary>
    /// Off (default): the identity protector, nothing else. ReadBoth or WriteBlind need the P1 blind indexer (<c>TenantEncryption:Enabled</c>, a KEK and
    /// the directory key store), otherwise the host refuses to start rather than silently keep the clear text.
    /// </summary>
    public static IServiceCollection AddBlindFingerprint(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = BlindFingerprintSettings.From(configuration);
        var envelopeCipher = configuration.GetValue<bool>("TenantEncryption:Enabled");
        if (settings.Mode == BlindFingerprintMode.Off)
        {
            services.AddSingleton<IFingerprintProtector>(PassthroughFingerprintProtector.Instance);
            return services;
        }

        if (!envelopeCipher)
        {
            throw new InvalidOperationException($"{BlindFingerprintSettings.FlagKey} or {BlindFingerprintSettings.ReadKey} is true but TenantEncryption:Enabled is not: the blind fingerprint needs the per-tenant index key and a durable key store.");
        }

        services.AddSingleton(settings);
        services.AddSingleton<IFingerprintProtector>(sp => new BlindFingerprintProtector(sp.GetRequiredService<IBlindIndexer>(), settings.Mode));
        services.AddSingleton(BlindFingerprintBackfill.Create);
        return services;
    }
}

/// <summary>Per table result of a fingerprint backfill or verify pass.</summary>
/// <param name="Table">Database table.</param>
/// <param name="Found">Rows seen holding a clear fingerprint (backfill) or clear fingerprints remaining (verify).</param>
/// <param name="Rewritten">Rows rewritten to the blind form (zero in a dry run).</param>
/// <param name="Skipped">Rows whose value changed under the run (a concurrent edit); the next run picks them up.</param>
/// <param name="Collisions">Rows whose blind form already exists in the unique index (a duplicate that dedupe missed); left clear and reported.</param>
/// <param name="Blind">Rows already holding the blind form (verify only).</param>
internal sealed record FingerprintProgress(string Table, long Found, long Rewritten, long Skipped, long Collisions, long Blind);

/// <summary>
/// Backfill and verify of <c>transactions.fingerprint</c> and <c>merged_transactions.fingerprint</c> (tombstones carry the same clear text). Same
/// mechanics as <see cref="ColumnEncryptionBackfill"/>: direct Npgsql in the explicit RLS unscoped mode, keyset pages by (tenant, key), a
/// compare-and-swap per row, idempotent and resumable (a blind row is never selected), one audit event per batch, and a dry run that only
/// counts. The new value is computed from the stored clear fingerprint, not from the description, so the occurrence suffix and the provider id
/// anchoring survive exactly. It cannot be undone from the database alone (the hash is one way): see the addendum's rollback note.
/// </summary>
internal sealed class BlindFingerprintBackfill(IReadOnlyList<NpgsqlDataSource> dataSources, IBlindIndexer indexer, IAuditLog? audit, TimeProvider clock)
{
    /// <summary>One database (sharding off).</summary>
    public BlindFingerprintBackfill(NpgsqlDataSource dataSource, IBlindIndexer indexer, IAuditLog? audit, TimeProvider clock)
        : this([dataSource], indexer, audit, clock)
    {
    }

    public const int DefaultBatchSize = 500;

    private static readonly (string Table, string Key)[] Targets = [("transactions", "id"), ("merged_transactions", "duplicate_id")];

    public static BlindFingerprintBackfill Create(IServiceProvider services)
    {
        var shards = services.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>(); // ADR 0023 P5: tenant rows live on every shard
        return new([.. shards.Names.Select(shards.DataSource)], services.GetRequiredService<IBlindIndexer>(), services.GetService<IAuditLog>(), services.GetRequiredService<TimeProvider>());
    }

    private static FingerprintProgress Sum(List<FingerprintProgress> parts) => parts.Count == 1
        ? parts[0]
        : new FingerprintProgress(parts[0].Table, parts.Sum(p => p.Found), parts.Sum(p => p.Rewritten), parts.Sum(p => p.Skipped), parts.Sum(p => p.Collisions), parts.Sum(p => p.Blind));

    public async Task<IReadOnlyList<FingerprintProgress>> RunAsync(bool dryRun, int batchSize = DefaultBatchSize, Guid? onlyTenant = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        var results = new List<FingerprintProgress>();
        foreach (var (table, key) in Targets)
        {
            var parts = new List<FingerprintProgress>();
            foreach (var source in dataSources)
            {
                parts.Add(await BackfillTableAsync(source, table, key, dryRun, batchSize, onlyTenant, ct));
            }

            results.Add(Sum(parts));
        }

        return results;
    }

    public async Task<IReadOnlyList<FingerprintProgress>> VerifyAsync(Guid? onlyTenant = null, CancellationToken ct = default)
    {
        var results = new List<FingerprintProgress>();
        foreach (var (table, _) in Targets)
        {
            var parts = new List<FingerprintProgress>();
            foreach (var source in dataSources)
            {
                await using var conn = await OpenAsync(source, ct);
                await using var count = new NpgsqlCommand(
                    $"SELECT count(*) FILTER (WHERE fingerprint NOT LIKE 'b1:%' AND fingerprint NOT LIKE 'b1p:%'), " +
                    $"count(*) FILTER (WHERE fingerprint LIKE 'b1:%' OR fingerprint LIKE 'b1p:%') " +
                    $"FROM \"{table}\" WHERE fingerprint IS NOT NULL AND (@only IS NULL OR tenant_id = @only)", conn);
                count.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
                await using var reader = await count.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                parts.Add(new FingerprintProgress(table, reader.GetInt64(0), 0, 0, 0, reader.GetInt64(1)));
            }

            results.Add(Sum(parts));
        }

        return results;
    }

    private async Task<FingerprintProgress> BackfillTableAsync(NpgsqlDataSource dataSource, string table, string keyColumn, bool dryRun, int batchSize, Guid? onlyTenant, CancellationToken ct)
    {
        long found = 0, written = 0, skipped = 0, collisions = 0;
        var (lastTenant, lastKey) = (Guid.Empty, Guid.Empty);
        await using var conn = await OpenAsync(dataSource, ct);
        while (true)
        {
            var page = new List<(Guid Tenant, Guid Key, string Value)>();
            await using (var read = new NpgsqlCommand(
                $"SELECT tenant_id, \"{keyColumn}\", fingerprint FROM \"{table}\" " +
                $"WHERE fingerprint IS NOT NULL AND fingerprint NOT LIKE 'b1:%' AND fingerprint NOT LIKE 'b1p:%' AND (tenant_id, \"{keyColumn}\") > (@t, @k) " +
                $"AND (@only IS NULL OR tenant_id = @only) ORDER BY tenant_id, \"{keyColumn}\" LIMIT @n", conn))
            {
                read.Parameters.AddWithValue("t", lastTenant);
                read.Parameters.AddWithValue("k", lastKey);
                read.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyTenant ?? DBNull.Value });
                read.Parameters.AddWithValue("n", batchSize);
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    page.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            found += page.Count;
            long batchWritten = 0, batchCollisions = 0;
            if (!dryRun)
            {
                foreach (var (tenant, key, clear) in page)
                {
                    await using var update = new NpgsqlCommand(
                        $"UPDATE \"{table}\" SET fingerprint = @new WHERE tenant_id = @t AND \"{keyColumn}\" = @k AND fingerprint = @old", conn);
                    update.Parameters.AddWithValue("new", BlindFingerprint.Of(indexer, tenant, clear));
                    update.Parameters.AddWithValue("t", tenant);
                    update.Parameters.AddWithValue("k", key);
                    update.Parameters.AddWithValue("old", clear);
                    try
                    {
                        if (await update.ExecuteNonQueryAsync(ct) == 1)
                        {
                            batchWritten++;
                        }
                        else
                        {
                            skipped++;
                        }
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
                    {
                        batchCollisions++; // the blind form already exists for this tenant: leave the clear row for a human to look at
                    }
                }

                written += batchWritten;
                collisions += batchCollisions;
            }

            (lastTenant, lastKey) = (page[^1].Tenant, page[^1].Key);
            if (!dryRun)
            {
                await RecordAsync($"{table} batch={page.Count} rewritten={batchWritten} collisions={batchCollisions} last={lastTenant:D}/{lastKey:D}", lastTenant, ct);
            }
        }

        return new FingerprintProgress(table, found, written, skipped, collisions, 0);
    }

    private static async Task<NpgsqlConnection> OpenAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            await RlsSession.UnscopeAsync(conn, "fingerprint-backfill", ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private async Task RecordAsync(string detail, Guid tenant, CancellationToken ct)
    {
        if (audit is not null)
        {
            await audit.AppendAsync(new AuditEvent("fingerprint.backfill", "system", tenant, detail, null, null, null, clock.GetUtcNow()), ct);
        }
    }
}
