using FlowLedger.Application.Features.Query;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Application.Features.Transactions;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Persistence.Repositories;

/// <summary>
/// SQL <c>GROUP BY</c> over the tenant's transactions for the dashboard aggregations (#160). The tenant query filter scopes every read.
/// Plain transactions and the parts of split transactions are grouped by two queries (a split transaction counts once per part, with
/// the part's amount and category), and the caller merges them.
/// </summary>
internal sealed class EfTransactionAggregateStore(FlowLedgerDbContext db) : ITransactionAggregateStore
{
    private readonly TransactionTextOptions _text = TransactionTextOptions.Of(db);

    public async Task<IReadOnlyList<Transaction>> ListTransferCandidatesAsync(int max, CancellationToken ct = default)
    {
        var real = db.Transactions.AsNoTracking().Where(TransactionStatusExtensions.RealTransaction);
        const int window = TransferDetector.WindowDays;
        return await real
            .Where(a => real.Any(b =>
                b.Id != a.Id
                && b.AccountId != a.AccountId
                && b.Amount.Amount == a.Amount.Amount
                && b.Amount.Currency == a.Amount.Currency
                && (b.PostedDate ?? b.EffectiveDate) >= (a.PostedDate ?? a.EffectiveDate).AddDays(-window)
                && (b.PostedDate ?? b.EffectiveDate) <= (a.PostedDate ?? a.EffectiveDate).AddDays(window)))
            .OrderByDescending(t => t.EffectiveDate)
            .ThenBy(t => t.Id)
            .Take(max)
            .ToListAsync(ct);
    }

    /// <summary>A transaction (or one part of a split one) reduced to what the groupings need.</summary>
    private sealed class Row
    {
        public CategoryId? Category { get; init; }
        public string Merchant { get; init; } = string.Empty;
        public DateOnly Date { get; init; }
        public DateOnly Effective { get; init; }
        public TransactionDirection Direction { get; init; }
        public decimal Amount { get; init; }
    }

    public async Task<IReadOnlyList<AggregateGroup>> GroupAsync(AggregateFilter filter, AggregateShape shape, CancellationToken ct = default)
    {
        var excludedAccounts = filter.ExcludedAccountIds.Select(id => new AccountId(id)).ToList();
        var transferIds = filter.TransferIds.ToList();
        var nonSpending = filter.NonSpendingCategoryIds.Select(CategoryId.From).ToList();

        var q = db.Transactions.AsNoTracking().Where(TransactionStatusExtensions.RealTransaction);
        if (excludedAccounts.Count > 0)
        {
            q = q.Where(t => !excludedAccounts.Contains(t.AccountId));
        }

        if (transferIds.Count > 0)
        {
            q = q.Where(t => !transferIds.Contains(t.Id));
        }

        if (filter.From is { } from)
        {
            q = q.Where(t => (t.PostedDate ?? t.EffectiveDate) >= from);
        }

        if (filter.To is { } to)
        {
            q = q.Where(t => (t.PostedDate ?? t.EffectiveDate) <= to);
        }

        if (filter.DebitsOnly)
        {
            q = q.Where(t => t.Direction == TransactionDirection.Debit);
        }

        // A category the user marked Transfer/Investments is "not spending" on the row's own category (a split row: the part's category).
        var plain = q.Where(t => !t.Splits.Any());
        if (nonSpending.Count > 0)
        {
            plain = plain.Where(t => t.CategoryId == null || !nonSpending.Contains(t.CategoryId.Value));
        }

        var parts = q.Where(t => t.Splits.Any()).SelectMany(t => t.Splits, (t, s) => new { t, s });
        if (nonSpending.Count > 0)
        {
            parts = parts.Where(x => x.s.CategoryId == null || !nonSpending.Contains(x.s.CategoryId.Value));
        }

        if (_text.Enabled && shape == AggregateShape.Merchant)
        {
            var plainMerchants = plain.Select(t => new MerchantRow(
                t.Id, EF.Property<TenantId>(t, "TenantId"), t.Direction, t.Amount.Amount, t.EffectiveDate, StoredText.Of(t.MerchantName), StoredText.Of(t.Description)));
            var splitMerchants = parts.Select(x => new MerchantRow(
                x.t.Id, EF.Property<TenantId>(x.t, "TenantId"), x.t.Direction, x.s.Amount.Amount, x.t.EffectiveDate, StoredText.Of(x.t.MerchantName), StoredText.Of(x.t.Description)));
            return await GroupByMerchantInMemoryAsync(plainMerchants, splitMerchants, ct);
        }

        // With encrypted text only the merchant shape needs the text, and it took the in-memory route above: the projection below must not name a text column.
        var plainRows = _text.Enabled
            ? plain.Select(t => new Row
            {
                Category = t.CategoryId,
                Date = t.PostedDate ?? t.EffectiveDate,
                Effective = t.EffectiveDate,
                Direction = t.Direction,
                Amount = t.Amount.Amount,
            })
            : plain.Select(t => new Row
            {
                Category = t.CategoryId,
                Merchant = t.MerchantName == null || t.MerchantName.Trim() == string.Empty ? t.Description : t.MerchantName,
                Date = t.PostedDate ?? t.EffectiveDate,
                Effective = t.EffectiveDate,
                Direction = t.Direction,
                Amount = t.Amount.Amount,
            });

        var splitRows = _text.Enabled
            ? parts.Select(x => new Row
            {
                Category = x.s.CategoryId,
                Date = x.t.PostedDate ?? x.t.EffectiveDate,
                Effective = x.t.EffectiveDate,
                Direction = x.t.Direction,
                Amount = x.s.Amount.Amount,
            })
            : parts.Select(x => new Row
            {
                Category = x.s.CategoryId,
                Merchant = x.t.MerchantName == null || x.t.MerchantName.Trim() == string.Empty ? x.t.Description : x.t.MerchantName,
                Date = x.t.PostedDate ?? x.t.EffectiveDate,
                Effective = x.t.EffectiveDate,
                Direction = x.t.Direction,
                Amount = x.s.Amount.Amount,
            });

        var groups = await GroupRowsAsync(plainRows, shape, ct);
        groups.AddRange(await GroupRowsAsync(splitRows, shape, ct));
        return groups;
    }

    /// <summary>One plain transaction, or one part of a split one, reduced to what the merchant grouping needs; the merchant and description stay sealed until asked for.</summary>
    private sealed record MerchantRow(Guid Id, TenantId Tenant, TransactionDirection Direction, decimal Amount, DateOnly Effective, string? StoredMerchant, string? StoredDescription);

    /// <summary>
    /// Merchant grouping with encrypted text (issue #296): the plain transactions and the parts of the split ones are streamed as lean rows, the merchant is the merchant
    /// name or, when that is blank, the description (opened only then), and the groups are summed here. Same rows, same sums, same keys as the SQL <c>GROUP BY</c>.
    /// </summary>
    private async Task<List<AggregateGroup>> GroupByMerchantInMemoryAsync(IQueryable<MerchantRow> plain, IQueryable<MerchantRow> splitParts, CancellationToken ct)
    {
        // Like the SQL path, the plain rows and the split parts are grouped separately (the caller merges them).
        var plainGroups = new Dictionary<string, (decimal Debit, decimal Credit, long Rows, DateOnly Newest)>(StringComparer.Ordinal);
        var splitGroups = new Dictionary<string, (decimal Debit, decimal Credit, long Rows, DateOnly Newest)>(StringComparer.Ordinal);

        async Task FillAsync(IQueryable<MerchantRow> source, Dictionary<string, (decimal Debit, decimal Credit, long Rows, DateOnly Newest)> groups)
        {
            await foreach (var row in source.Take(TransactionTextOptions.ScanLimit).AsAsyncEnumerable().WithCancellation(ct))
            {
                var merchant = _text.Open(row.StoredMerchant, row.Tenant.Value, "merchant_name", row.Id) is { } name && name.Trim(' ').Length > 0
                    ? name
                    : _text.Open(row.StoredDescription, row.Tenant.Value, "description", row.Id) ?? string.Empty;
                var (debit, credit, rows, newest) = groups.GetValueOrDefault(merchant);
                groups[merchant] = (
                    debit + (row.Direction == TransactionDirection.Debit ? row.Amount : 0m),
                    credit + (row.Direction == TransactionDirection.Credit ? row.Amount : 0m),
                    rows + 1,
                    rows == 0 || row.Effective > newest ? row.Effective : newest);
            }
        }

        await FillAsync(plain, plainGroups);
        await FillAsync(splitParts, splitGroups);
        return plainGroups.Concat(splitGroups)
            .Select(g => new AggregateGroup(null, g.Key, 0, 0, g.Value.Debit, g.Value.Credit, g.Value.Rows, g.Value.Newest)).ToList();
    }

    private static async Task<List<AggregateGroup>> GroupRowsAsync(IQueryable<Row> rows, AggregateShape shape, CancellationToken ct)
    {
        switch (shape)
        {
            case AggregateShape.Category:
                {
                    var result = await rows.GroupBy(r => r.Category).Select(g => new
                    {
                        g.Key,
                        Debit = g.Sum(r => r.Direction == TransactionDirection.Debit ? r.Amount : 0m),
                        Credit = g.Sum(r => r.Direction == TransactionDirection.Credit ? r.Amount : 0m),
                        Rows = g.LongCount(),
                        Newest = g.Max(r => r.Effective),
                    }).ToListAsync(ct);
                    return result.Select(g => new AggregateGroup(g.Key?.Value, null, 0, 0, g.Debit, g.Credit, g.Rows, g.Newest)).ToList();
                }

            case AggregateShape.Merchant:
                {
                    var result = await rows.GroupBy(r => r.Merchant).Select(g => new
                    {
                        g.Key,
                        Debit = g.Sum(r => r.Direction == TransactionDirection.Debit ? r.Amount : 0m),
                        Credit = g.Sum(r => r.Direction == TransactionDirection.Credit ? r.Amount : 0m),
                        Rows = g.LongCount(),
                        Newest = g.Max(r => r.Effective),
                    }).ToListAsync(ct);
                    return result.Select(g => new AggregateGroup(null, g.Key, 0, 0, g.Debit, g.Credit, g.Rows, g.Newest)).ToList();
                }

            default:
                {
                    var result = await rows.GroupBy(r => new { r.Date.Year, r.Date.Month }).Select(g => new
                    {
                        g.Key.Year,
                        g.Key.Month,
                        Debit = g.Sum(r => r.Direction == TransactionDirection.Debit ? r.Amount : 0m),
                        Credit = g.Sum(r => r.Direction == TransactionDirection.Credit ? r.Amount : 0m),
                        Rows = g.LongCount(),
                        Newest = g.Max(r => r.Effective),
                    }).ToListAsync(ct);
                    return result.Select(g => new AggregateGroup(null, null, g.Year, g.Month, g.Debit, g.Credit, g.Rows, g.Newest)).ToList();
                }
        }
    }
}
