using System.Globalization;

namespace FlowLedger.Application.Features.Setup;

/// <summary>Stage ids of the pre-flight rehearsals hub (issue #338), in dependency order.</summary>
internal static class RehearsalStages
{
    public const string Escrow = "escrow";
    public const string Duplicates = "duplicates";
    public const string Stripe = "stripe";
    public const string Smtp = "smtp";

    public static readonly IReadOnlyList<string> All = [Escrow, Duplicates, Stripe, Smtp];
}

/// <summary>What a stage can be. <see cref="NotApplicable"/> counts as satisfied: there is nothing on this host to rehearse.</summary>
internal static class RehearsalState
{
    public const string NotRun = "not-run";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string NotApplicable = "not-applicable";
}

/// <summary>The operation was refused and nothing was changed. The message is for the operator and carries no secret.</summary>
internal sealed class RehearsalRefusedException(string message) : InvalidOperationException(message);

/// <summary>What a KEK escrow read-back proved. <see cref="Outcome"/> is proven, not-proven or invalid-key. No member carries key material.</summary>
internal sealed record EscrowProof(string Outcome, string Message, string? EscrowKekId, string? CurrentKekId, int KeysTotal, int Unwrapped, int OnOtherKek, int Failed)
{
    public bool Proven => string.Equals(Outcome, "proven", StringComparison.Ordinal);
}

/// <summary>
/// Port: proves a pasted escrow copy of the key-encryption key against the running one (Infrastructure: <c>KeyLifecycle.VerifyEscrowAsync</c>, which unwraps
/// every wrapped data key with a provider built from the pasted key alone). The pasted value is parsed in memory, zeroed and never stored, logged or returned.
/// </summary>
internal interface IEscrowRehearsal
{
    /// <summary>False when column encryption or the tenant directory is off: there is no KEK to rehearse.</summary>
    bool Available { get; }

    /// <summary>Id of the KEK this host runs with, or null when unavailable.</summary>
    string? CurrentKekId { get; }

    /// <summary>
    /// Key id (<see cref="SetupKeys.KeyId"/>) of the directory key this host runs with, from <c>TenantProtection:DirectoryKey</c> or the first valid line of
    /// <c>TenantProtection:DirectoryKeyFile</c>, or null when none is configured. Only the id leaves the adapter.
    /// </summary>
    string? DirectoryKeyId { get; }

    Task<EscrowProof> ProveAsync(string pastedKek, CancellationToken ct);
}

internal sealed record DuplicateTenantInfo(
    Guid Id, string Status, DateTimeOffset CreatedUtc, int Logins, IReadOnlyList<string> Emails, DateTimeOffset? LastLoginUtc, int Accounts, int Transactions, bool IsHousehold);

internal sealed record DuplicatePairInfo(Guid TenantA, Guid TenantB, int RowsA, int RowsB, int Matched, double Coverage);

internal sealed record DuplicateDetection(IReadOnlyList<DuplicateTenantInfo> Tenants, IReadOnlyList<DuplicatePairInfo> Pairs, Guid? Recommended, string Reasoning);

/// <summary>The newest backup run, as the removal gate sees it.</summary>
internal sealed record BackupFacts(DateTimeOffset FinishedUtc, bool Ok, bool DrillOk, string? Error)
{
    public bool Verified => Ok && DrillOk;
}

internal sealed record DuplicateRemoval(bool Executed, int Rows, int Files, int? TransactionsRemaining);

/// <summary>
/// Port: the ADR 0014 duplicate-tenant cleanup (Infrastructure: <c>DuplicateTenantCleanup</c>). It reads and erases through the host-wide unscoped context
/// (the same path as <c>backup-now</c> and tenant offboarding), so it works inside the API process as well as from the CLI. Primary shard only.
/// </summary>
internal interface IDuplicateTenantRehearsal
{
    Task<DuplicateDetection> DetectAsync(CancellationToken ct);

    Task<BackupFacts?> LatestBackupAsync(CancellationToken ct);

    /// <summary>Takes a verified snapshot and restore drill now (the same code as <c>backup-now</c>).</summary>
    Task<BackupFacts> SnapshotAsync(CancellationToken ct);

    string ConfirmationTokenFor(Guid tenantId);

    /// <summary>Erases one tenant. Throws <see cref="RehearsalRefusedException"/> (nothing changed) when it is not a detected mirror, is the household, or no verified recent backup exists.</summary>
    Task<DuplicateRemoval> RemoveAsync(Guid tenantId, string confirmation, CancellationToken ct);
}

/// <summary>One rehearsal as the hub shows it. <see cref="Notes"/> are extra one-line facts (key escrow confirmations, test mode, scope).</summary>
internal sealed record RehearsalStageView(
    string Id, int Order, string Title, string State, DateTimeOffset? DateUtc, string Detail, string? Prerequisite, IReadOnlyList<string> Notes);

internal sealed record RehearsalOverview(IReadOnlyList<RehearsalStageView> Stages, int PassedCount, int TotalCount);

internal sealed record EscrowRehearsalOutcome(bool Proven, string Message, IReadOnlyList<string> Lines, RehearsalOverview Overview);

internal sealed record DuplicateTenantView(
    Guid Id, string Status, DateTimeOffset CreatedUtc, int Logins, IReadOnlyList<string> Emails, DateTimeOffset? LastLoginUtc, int Accounts, int Transactions,
    bool IsHousehold, bool InMirroredPair, bool Recommended, bool Removable, string? ConfirmationToken);

internal sealed record DuplicatePairView(Guid TenantA, Guid TenantB, int RowsA, int RowsB, int Matched, double Coverage, bool MatchesAdr);

internal sealed record DuplicateBackupView(DateTimeOffset? FinishedUtc, bool Verified, bool Fresh, int? AgeMinutes);

internal sealed record DuplicateDetectionView(
    IReadOnlyList<DuplicateTenantView> Tenants,
    IReadOnlyList<DuplicatePairView> Pairs,
    string Reasoning,
    int ExpectedMirrorRows,
    string Scope,
    DuplicateBackupView Backup,
    RehearsalOverview Overview);

internal sealed record DuplicateSnapshotOutcome(bool Ok, string Message, DuplicateBackupView Backup, RehearsalOverview Overview);

internal sealed record DuplicateRemovalView(bool Ok, string Message, int Rows, int Files, int? TransactionsRemaining, RehearsalOverview Overview);

/// <summary>Helpers for the stages whose own services (Stripe provisioning, SMTP diagnostics) record a result into the hub.</summary>
internal static class RehearsalFlags
{
    public const int MaxDetail = 500;

    public static Task RecordAsync(ISetupStore store, string stage, DateTimeOffset now, IReadOnlyList<(string Name, string? Value)> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(items);
        var writes = items.Select(i => new SetupValueWrite(
            SetupRegistry.RehearsalFlag(stage, i.Name), i.Value is { Length: > MaxDetail } ? i.Value[..MaxDetail] : i.Value, false)).ToList();
        return store.SaveValuesAsync(SetupRegistry.Rehearsal, writes, now, ct);
    }

    public static string Date(DateTimeOffset at) => at.ToString("o", CultureInfo.InvariantCulture);
}
