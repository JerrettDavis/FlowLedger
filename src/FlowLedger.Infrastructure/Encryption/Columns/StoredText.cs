namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// The one sanctioned way to name an encrypted column in a LINQ query (ADR 0023 P4). <c>StoredText.Of(t.Description)</c> in a final projection makes EF fetch the
/// stored envelope and hand it to the client, where the caller opens it with <see cref="TransactionTextOptions.Open"/> under the row's own tenant, table,
/// column and id. The query guard lets it through and rejects every other mention (filter, sort, group, aggregate, join, plain projection), so
/// ciphertext can never be compared or returned as if it were text. EF cannot translate the method, so it only ever runs on the client over the fetched value.
/// </summary>
internal static class StoredText
{
    public static string? Of(string? stored) => stored;
}
