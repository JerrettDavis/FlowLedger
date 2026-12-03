namespace FlowLedger.Infrastructure.Persistence.Repositories;

/// <summary>
/// The in-memory form of the keys the transaction stores used to compute in SQL over the text columns (ADR 0023 P4, issue #296). While
/// <c>TenantProtection:TransactionTextEncryption</c> is on those columns hold envelopes, so a store streams lean rows (<see cref="TextRow"/>,
/// <see cref="BreakdownRow"/>), opens the columns it needs under each row's own context and applies these on the plaintext. With the flag off the SQL
/// forms stay in use; the parity tests run both on the same data.
/// </summary>
internal static class TransactionTextQueries
{
    /// <summary>
    /// Text order of the in-memory sort: case-insensitive, then ordinal for strings that differ only by case. It is the same on every host (no ICU, glibc
    /// or musl dependency), groups "shell" with "Shell" the way a person reads a merchant list, and equals a C-locale <c>ORDER BY</c> for text without
    /// mixed-case initials. A database with a linguistic collation (<c>en_US.UTF-8</c>) also ignores punctuation and accents at the first level, which this
    /// order does not; the date, created-at and id tie-breaks are identical either way.
    /// </summary>
    public static readonly IComparer<string> TextOrder = Comparer<string>.Create((a, b) =>
    {
        var c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    });

    /// <summary>The search term as the SQL path lower-cases it.</summary>
    public static string Term(string search) => search.Trim().ToLowerInvariant();
}
