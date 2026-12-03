using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Persistence.Repositories;

/// <summary>
/// Lean projections for the in-memory text paths (ADR 0023 P4, issue #296). Loading a full <c>Transaction</c> entity to read three strings costs several
/// times the decryption itself (owned Money, splits, the materialization interceptor on every owned type); these rows carry only the plaintext columns
/// the question needs plus the stored (envelope) text, which is opened lazily, column by column, with the row's own tenant and id: a search that
/// matches on the description never decrypts the notes.
/// </summary>
internal sealed record TextRow(
    Guid Id, TenantId Tenant, DateOnly Effective, DateTimeOffset Created, string? StoredDescription, string? StoredMerchant, string? StoredNotes, string? StoredSuggested)
{
    public static IQueryable<TextRow> Of(IQueryable<Transaction> query) => query.Select(t => new TextRow(
        t.Id, EF.Property<TenantId>(t, "TenantId"), t.EffectiveDate, t.CreatedAt,
        StoredText.Of(t.Description), StoredText.Of(t.MerchantName), StoredText.Of(t.Notes), StoredText.Of(t.SuggestedName)));

    public string Description(TransactionTextOptions o) => o.Open(StoredDescription, Tenant.Value, "description", Id) ?? string.Empty;

    /// <summary>The search match of the SQL path: description, merchant or notes contains the lower-cased term. Short-circuits so later columns are not opened once one matches.</summary>
    public bool Matches(TransactionTextOptions o, string loweredTerm)
        => Description(o).ToLowerInvariant().Contains(loweredTerm, StringComparison.Ordinal)
        || (o.Open(StoredMerchant, Tenant.Value, "merchant_name", Id) is { } m && m.ToLowerInvariant().Contains(loweredTerm, StringComparison.Ordinal))
        || (o.Open(StoredNotes, Tenant.Value, "notes", Id) is { } n && n.ToLowerInvariant().Contains(loweredTerm, StringComparison.Ordinal));

    /// <summary><c>COALESCE(merchant_name, suggested_name, description)</c>, opening a column only when the one before it is null.</summary>
    public string MerchantSortKey(TransactionTextOptions o)
        => o.Open(StoredMerchant, Tenant.Value, "merchant_name", Id) ?? o.Open(StoredSuggested, Tenant.Value, "suggested_name", Id) ?? Description(o);
}

/// <summary>One transaction reduced to what the breakdown groups and filters need; the merchant and tags stay sealed until asked for.</summary>
internal sealed record BreakdownRow(
    Guid Id, TenantId Tenant, CategoryId? Category, AccountId Account, decimal Amount, DateOnly Effective, DateOnly? Posted, string? StoredMerchant, string? StoredTags)
{
    public static IQueryable<BreakdownRow> Of(IQueryable<Transaction> query) => query.Select(t => new BreakdownRow(
        t.Id, EF.Property<TenantId>(t, "TenantId"), t.CategoryId, t.AccountId, t.Amount.Amount, t.EffectiveDate, t.PostedDate,
        StoredText.Of(t.MerchantName), StoredText.Of(EF.Property<string?>(t, "_tags"))));

    public DateOnly Day => Posted ?? Effective;

    public string? Merchant(TransactionTextOptions o) => o.Open(StoredMerchant, Tenant.Value, "merchant_name", Id);

    /// <summary>The comma-joined tags as stored (null for none; an empty string counts as none, like the SQL path).</summary>
    public string? Tags(TransactionTextOptions o) => o.Open(StoredTags, Tenant.Value, "tags", Id) is { Length: > 0 } tags ? tags : null;
}
