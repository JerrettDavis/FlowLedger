namespace FlowLedger.Application.Abstractions;

/// <summary>
/// ADR 0023 P4 follow-up: turns the clear-text transaction fingerprint (<c>account|date|amount|DESCRIPTION</c>, or <c>pid:id|account</c>) into the
/// form that is stored under the unique <c>(tenant, fingerprint)</c> index, and lists every form a transaction may already be stored in.
/// Producers (CSV import, provider sync) compute the raw value as they always did, keep it in memory only, and go through this for anything that
/// is persisted or compared against the database. With the blind fingerprint off both methods are the identity.
/// </summary>
internal interface IFingerprintProtector
{
    /// <summary>The form to persist for a new or settled row. Idempotent: a value already in blind form is returned unchanged.</summary>
    string Stored(Guid tenantId, string rawFingerprint);

    /// <summary>
    /// Every form the same logical fingerprint can have in the database, <see cref="Stored"/> first. Dedupe, tombstone and pending-settlement
    /// lookups match any of them, which is what keeps dedupe correct while old (clear) and new (blind) rows coexist.
    /// </summary>
    IReadOnlyList<string> Forms(Guid tenantId, string rawFingerprint);
}

/// <summary>The default: fingerprints stay exactly as they were (clear text).</summary>
internal sealed class PassthroughFingerprintProtector : IFingerprintProtector
{
    public static PassthroughFingerprintProtector Instance { get; } = new();

    public string Stored(Guid tenantId, string rawFingerprint) => rawFingerprint;

    public IReadOnlyList<string> Forms(Guid tenantId, string rawFingerprint) => [rawFingerprint];
}

/// <summary>
/// The protector used by a handler or service that was built without one (direct construction in tests). The hosts always inject the
/// configured one; tests set <see cref="Current"/> to run their whole suite with the blind fingerprint on.
/// </summary>
internal static class FingerprintProtectorDefault
{
    public static IFingerprintProtector Current { get; set; } = PassthroughFingerprintProtector.Instance;
}
