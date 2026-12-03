namespace FlowLedger.Domain.ValueObjects;

/// <summary>
/// Deterministic fingerprint used for transaction deduplication.
/// Built from provider ID (when available), account, date, amount, and normalised description.
/// Two fingerprints that are equal represent the same real-world transaction event,
/// enabling pending-to-posted transitions without double counting.
/// </summary>
public sealed record TransactionFingerprint
{
    public string Value { get; }

    /// <summary>Stored form of a clear fingerprint that was keyed-hashed (ADR 0023 blind index): <c>b1:</c> + hex HMAC.</summary>
    public const string BlindPrefix = "b1:";

    /// <summary>Same, for a fingerprint anchored to a provider transaction id (the marker duplicate detection relies on).</summary>
    public const string BlindProviderPrefix = "b1p:";

    private TransactionFingerprint(string value) => Value = value;

    /// <summary>
    /// Wraps a value read back from, or about to be written to, the database: either a clear fingerprint (<see cref="Create"/>) or its blind
    /// form. No validation beyond non-blank; the producers compute it.
    /// </summary>
    public static TransactionFingerprint FromStored(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new Exceptions.EmptyStringException(nameof(value));
        }

        return new TransactionFingerprint(value);
    }

    /// <summary>True when the fingerprint is anchored to a provider/bank transaction id (clear <c>pid:</c> or its blind form), not to the description.</summary>
    public bool IsProviderAnchored =>
        Value.StartsWith("pid:", StringComparison.Ordinal) || Value.StartsWith(BlindProviderPrefix, StringComparison.Ordinal);

    /// <summary>True when the stored value is a blind-index hash rather than the clear text.</summary>
    public bool IsBlind =>
        Value.StartsWith(BlindPrefix, StringComparison.Ordinal) || Value.StartsWith(BlindProviderPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Creates a fingerprint. When <paramref name="providerTransactionId"/> is supplied it
    /// anchors the fingerprint to the provider's identity; otherwise the combination of
    /// account + date + amount + description provides a strong-enough hash for manual imports.
    /// </summary>
    public static TransactionFingerprint Create(
        AccountId accountId,
        DateOnly postedDate,
        decimal amount,
        string normalizedDescription,
        string? providerTransactionId = null,
        int occurrence = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(occurrence);

        if (string.IsNullOrWhiteSpace(normalizedDescription))
        {
            throw new Exceptions.EmptyStringException(nameof(normalizedDescription));
        }

        var raw = string.IsNullOrWhiteSpace(providerTransactionId)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{accountId.Value}|{postedDate:O}|{amount:F4}|{normalizedDescription.ToUpperInvariant()}")
            : $"pid:{providerTransactionId}|{accountId.Value}";

        // Occurrence 0 keeps the historical value so stored fingerprints stay valid; the Nth identical
        // provider-less row on the same day (n >= 1) gets a "|n" suffix so genuine repeats stay distinct.
        if (occurrence > 0 && string.IsNullOrWhiteSpace(providerTransactionId))
        {
            raw = $"{raw}|{occurrence}";
        }

        return new TransactionFingerprint(raw);
    }

    /// <summary>
    /// Creates a fingerprint from a raw (un-normalised) description, normalising it with
    /// <see cref="NormalizeDescription"/>. Shared by CSV import and provider sync so both dedupe identically.
    /// </summary>
    public static TransactionFingerprint FromRawDescription(
        AccountId accountId,
        DateOnly postedDate,
        decimal amount,
        string rawDescription,
        string? providerTransactionId = null,
        int occurrence = 0)
        => Create(accountId, postedDate, amount, NormalizeDescription(rawDescription), providerTransactionId, occurrence);

    /// <summary>
    /// Stable description normalisation for fingerprinting: trim, collapse every run of whitespace to a single
    /// space, upper-case (invariant). Blank input becomes "UNKNOWN". Changing this changes every stored fingerprint.
    /// </summary>
    public static string NormalizeDescription(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "UNKNOWN";
        }

        return WhitespaceRun.Replace(raw.Trim(), " ").ToUpperInvariant();
    }

    private static readonly System.Text.RegularExpressions.Regex WhitespaceRun = new(@"\s+", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));

    public override string ToString() => Value;
}
