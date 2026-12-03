using Microsoft.Extensions.Configuration;
using Npgsql;

namespace FlowLedger.Infrastructure.DataSafety;

/// <summary>Counts from one <see cref="DataRetention.PruneAsync"/> run.</summary>
public sealed record RetentionResult(int SnapshotsBlanked, int LinkCodesDeleted, int ProviderCallsDeleted = 0);

/// <summary>How long ad-hoc tables keep data before <see cref="DataRetention"/> trims it (<c>Retention:*</c> configuration).</summary>
public sealed record RetentionSettings(TimeSpan MergeSnapshotAge, TimeSpan LinkCodeAge, TimeSpan ProviderCallAge)
{
    /// <summary>Provider-call ledger rows feed the daily/monthly call budgets (#65), so they are never trimmed below this floor.</summary>
    public static readonly TimeSpan MinProviderCallAge = TimeSpan.FromDays(35);

    public static RetentionSettings Default { get; } = new(TimeSpan.FromDays(90), TimeSpan.FromHours(24), TimeSpan.FromDays(180));

    /// <summary>
    /// Reads <c>Retention:MergeSnapshotDays</c> (default 90), <c>Retention:LinkCodeGraceHours</c> (default 24) and
    /// <c>Retention:ProviderCallDays</c> (default 180, floor 35 so the monthly call budget stays accurate); non-positive or missing
    /// values fall back to the default.
    /// </summary>
    public static RetentionSettings From(IConfiguration configuration)
    {
        var days = configuration.GetValue<int?>("Retention:MergeSnapshotDays");
        var hours = configuration.GetValue<int?>("Retention:LinkCodeGraceHours");
        var callDays = configuration.GetValue<int?>("Retention:ProviderCallDays");
        var callAge = callDays is > 0 ? TimeSpan.FromDays(callDays.Value) : Default.ProviderCallAge;
        return new RetentionSettings(
            days is > 0 ? TimeSpan.FromDays(days.Value) : Default.MergeSnapshotAge,
            hours is > 0 ? TimeSpan.FromHours(hours.Value) : Default.LinkCodeAge,
            callAge < MinProviderCallAge ? MinProviderCallAge : callAge);
    }
}

/// <summary>
/// Bounded-growth maintenance for tables that would otherwise grow forever (#181). Merge snapshots hold full transaction JSON
/// (financial PII) and are only needed for undo, so they are blanked after a while; the fingerprint tombstone is kept so a
/// re-import can never resurrect a merged row. Link codes are deleted once well past expiry.
/// </summary>
public sealed class DataRetention
{
    private readonly RetentionSettings _settings;
    private readonly IReadOnlyList<string> _connectionStrings;

    public DataRetention(string connectionString, RetentionSettings? settings = null)
        : this([connectionString], settings)
    {
    }

    /// <summary>ADR 0023 P5: one connection string per ledger shard; each is pruned in turn (the host-wide tables simply have no rows to prune off primary).</summary>
    internal DataRetention(IReadOnlyList<string> connectionStrings, RetentionSettings? settings = null)
    {
        _connectionStrings = connectionStrings;
        _settings = settings ?? RetentionSettings.Default;
    }

    /// <summary>Prunes using the configured ages.</summary>
    public Task<RetentionResult> PruneAsync(CancellationToken ct = default) => PruneAsync(_settings.MergeSnapshotAge, _settings.LinkCodeAge, _settings.ProviderCallAge, ct);

    public Task<RetentionResult> PruneAsync(TimeSpan snapshotAge, TimeSpan linkCodeAge, CancellationToken ct = default) =>
        PruneAsync(snapshotAge, linkCodeAge, RetentionSettings.Default.ProviderCallAge, ct);

    public async Task<RetentionResult> PruneAsync(TimeSpan snapshotAge, TimeSpan linkCodeAge, TimeSpan providerCallAge, CancellationToken ct = default)
    {
        var total = new RetentionResult(0, 0, 0);
        foreach (var connectionString in _connectionStrings)
        {
            var one = await PruneOneAsync(connectionString, snapshotAge, linkCodeAge, providerCallAge, ct);
            total = new RetentionResult(total.SnapshotsBlanked + one.SnapshotsBlanked, total.LinkCodesDeleted + one.LinkCodesDeleted, total.ProviderCallsDeleted + one.ProviderCallsDeleted);
        }

        return total;
    }

    private static async Task<RetentionResult> PruneOneAsync(string connectionString, TimeSpan snapshotAge, TimeSpan linkCodeAge, TimeSpan providerCallAge, CancellationToken ct)
    {
        await using var conn = await FlowLedger.Infrastructure.Persistence.Rls.RlsSession.OpenUnscopedAsync(connectionString, "retention", ct);

        var blanked = 0;
        if (await TableExistsAsync(conn, "merged_transactions", ct))
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE merged_transactions SET snapshot = '' WHERE snapshot <> '' AND merged_utc < now() - @age", conn);
            cmd.Parameters.AddWithValue("age", snapshotAge);
            blanked = await cmd.ExecuteNonQueryAsync(ct);
        }

        var deleted = 0;
        if (await TableExistsAsync(conn, "app_user_link_codes", ct))
        {
            await using var cmd = new NpgsqlCommand(
                "DELETE FROM app_user_link_codes WHERE expires_utc < now() - @age", conn);
            cmd.Parameters.AddWithValue("age", linkCodeAge);
            deleted = await cmd.ExecuteNonQueryAsync(ct);
        }

        var calls = 0;
        if (await TableExistsAsync(conn, "provider_api_calls", ct))
        {
            // Never below the budget window: a too-small configured/passed age would make the monthly budget undercount.
            var age = providerCallAge < RetentionSettings.MinProviderCallAge ? RetentionSettings.MinProviderCallAge : providerCallAge;
            await using var cmd = new NpgsqlCommand("DELETE FROM provider_api_calls WHERE occurred_utc < now() - @age", conn);
            cmd.Parameters.AddWithValue("age", age);
            calls = await cmd.ExecuteNonQueryAsync(ct);
        }

        return new RetentionResult(blanked, deleted, calls);
    }

    private static async Task<bool> TableExistsAsync(NpgsqlConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@t) IS NOT NULL", conn);
        cmd.Parameters.AddWithValue("t", "public." + table);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
