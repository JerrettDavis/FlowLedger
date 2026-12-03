using FlowLedger.Application.Abstractions;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Persistence.Repositories;

internal sealed class TransactionRepository : ITransactionRepository
{
    private readonly FlowLedgerDbContext _db;
    private readonly TransactionTextOptions _text;

    public TransactionRepository(FlowLedgerDbContext db)
    {
        _db = db;
        _text = TransactionTextOptions.Of(db);
    }

    public async Task<Transaction?> GetByIdAsync(TransactionId id, CancellationToken ct = default)
        => await _db.Transactions.FirstOrDefaultAsync(t => t.Id == id.Value, ct);

    public async Task<IReadOnlyList<Transaction>> ListAsync(
        AccountId? accountId = null,
        DateOnly? from = null,
        DateOnly? to = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        bool everydayOnly = false,
        string? search = null,
        TransactionSortKey sort = TransactionSortKey.Date,
        bool descending = true,
        TransactionFilter? filter = null)
    {
        if (_text.Enabled && (!string.IsNullOrWhiteSpace(search) || sort is TransactionSortKey.Merchant or TransactionSortKey.Description))
        {
            return await ListInMemoryAsync(accountId, from, to, skip, take, everydayOnly, search, sort, descending, filter, ct);
        }

        var query = await FilteredAsync(accountId, from, to, everydayOnly, search, ct, filter);

        // Sorted in SQL before paging, so "sort by amount" orders the whole result and not just the page on screen (#209).
        // Date (newest or oldest first by direction) is always the final tie-break, then CreatedAt and Id, so pages never overlap.
        IOrderedQueryable<Transaction> ordered = (sort, descending) switch
        {
            (TransactionSortKey.Merchant, false) => query.OrderBy(t => t.MerchantName ?? t.SuggestedName ?? t.Description),
            (TransactionSortKey.Merchant, true) => query.OrderByDescending(t => t.MerchantName ?? t.SuggestedName ?? t.Description),
            (TransactionSortKey.Description, false) => query.OrderBy(t => t.Description),
            (TransactionSortKey.Description, true) => query.OrderByDescending(t => t.Description),
            (TransactionSortKey.Amount, false) => query.OrderBy(t => t.Amount.Amount),
            (TransactionSortKey.Amount, true) => query.OrderByDescending(t => t.Amount.Amount),
            (_, false) => query.OrderBy(t => t.EffectiveDate),
            _ => query.OrderByDescending(t => t.EffectiveDate),
        };

        if (sort != TransactionSortKey.Date)
        {
            ordered = descending ? ordered.ThenByDescending(t => t.EffectiveDate) : ordered.ThenBy(t => t.EffectiveDate);
        }

        return await ordered
            .ThenByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Skip(skip)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Transaction>> ListAfterAsync(
        ITransactionRepository.TransactionKeyset? after, AccountId? accountId, DateOnly? from, DateOnly? to, int take, bool descending, bool everydayOnly,
        string? search, CancellationToken ct = default, TransactionFilter? filter = null)
    {
        var inMemorySearch = _text.Enabled && !string.IsNullOrWhiteSpace(search);
        var query = await FilteredAsync(accountId, from, to, everydayOnly, inMemorySearch ? null : search, ct, filter);

        // The same total order as ListAsync's date sort: date (direction as asked), then newest-created first, then id.
        if (after is { } k)
        {
            var (date, created, id) = (k.EffectiveDate, k.CreatedAt, k.Id);
            query = descending
                ? query.Where(t => t.EffectiveDate < date
                    || (t.EffectiveDate == date && (t.CreatedAt < created || (t.CreatedAt == created && t.Id.CompareTo(id) > 0))))
                : query.Where(t => t.EffectiveDate > date
                    || (t.EffectiveDate == date && (t.CreatedAt < created || (t.CreatedAt == created && t.Id.CompareTo(id) > 0))));
        }

        var ordered = descending ? query.OrderByDescending(t => t.EffectiveDate) : query.OrderBy(t => t.EffectiveDate);
        var ranked = ordered.ThenByDescending(t => t.CreatedAt).ThenBy(t => t.Id);
        if (inMemorySearch)
        {
            // The keyset and every non-text filter stayed in SQL; the text match runs on the decrypted rows of the stream and stops after one page.
            return await StreamMatchesAsync(ranked, TransactionTextQueries.Term(search!), skip: 0, take, ct);
        }

        return await ranked.Take(take).ToListAsync(ct);
    }

    /// <summary>
    /// Streams the lean rows of <paramref name="ordered"/> (non-text filters already applied in SQL), keeps the ones matching the search term and loads the requested
    /// page of them; reading stops once the page is full. Only the matching page is ever materialized as entities.
    /// </summary>
    private async Task<IReadOnlyList<Transaction>> StreamMatchesAsync(IQueryable<Transaction> ordered, string loweredTerm, int skip, int take, CancellationToken ct)
    {
        var ids = new List<Guid>(Math.Min(take, 1000));
        var seen = 0;
        await foreach (var row in TextRow.Of(ordered.Take(TransactionTextOptions.ScanLimit)).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!row.Matches(_text, loweredTerm))
            {
                continue;
            }

            if (seen++ < skip)
            {
                continue;
            }

            ids.Add(row.Id);
            if (ids.Count >= take)
            {
                break;
            }
        }

        return await LoadInOrderAsync(ids, ct);
    }

    /// <summary>The entities of <paramref name="ids"/>, in that order (a row deleted meanwhile is skipped).</summary>
    private async Task<IReadOnlyList<Transaction>> LoadInOrderAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var byId = new Dictionary<Guid, Transaction>(ids.Count);
        foreach (var chunk in ids.Chunk(1000))
        {
            foreach (var row in await _db.Transactions.AsNoTracking().Where(t => chunk.Contains(t.Id)).ToListAsync(ct))
            {
                byId[row.Id] = row;
            }
        }

        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    /// <summary>
    /// Text search and text sort with encrypted transaction text (issue #296). Date, id, account, category, status and amount filters, the date and amount
    /// orders and the keyset all stay SQL on plaintext columns. The text part runs in memory per tenant: a search streams the ordered rows and stops
    /// when the page is full; a text sort keeps only (id, dates, sort key) of every matching row, sorts those, and loads just the page.
    /// </summary>
    private async Task<IReadOnlyList<Transaction>> ListInMemoryAsync(
        AccountId? accountId, DateOnly? from, DateOnly? to, int skip, int take, bool everydayOnly, string? search, TransactionSortKey sort, bool descending,
        TransactionFilter? filter, CancellationToken ct)
    {
        var query = await FilteredAsync(accountId, from, to, everydayOnly, null, ct, filter);
        var term = string.IsNullOrWhiteSpace(search) ? null : TransactionTextQueries.Term(search);

        if (sort is not (TransactionSortKey.Merchant or TransactionSortKey.Description))
        {
            // Date and amount orders are plaintext: SQL orders, memory only matches the text.
            IOrderedQueryable<Transaction> ordered = (sort, descending) switch
            {
                (TransactionSortKey.Amount, false) => query.OrderBy(t => t.Amount.Amount).ThenBy(t => t.EffectiveDate),
                (TransactionSortKey.Amount, true) => query.OrderByDescending(t => t.Amount.Amount).ThenByDescending(t => t.EffectiveDate),
                (_, false) => query.OrderBy(t => t.EffectiveDate),
                _ => query.OrderByDescending(t => t.EffectiveDate),
            };
            return await StreamMatchesAsync(ordered.ThenByDescending(t => t.CreatedAt).ThenBy(t => t.Id), term!, skip, take, ct);
        }

        var keys = new List<(Guid Id, DateOnly Effective, DateTimeOffset Created, string Key)>();
        var scan = query.OrderByDescending(t => t.EffectiveDate).ThenByDescending(t => t.CreatedAt).ThenBy(t => t.Id).Take(TransactionTextOptions.ScanLimit);
        await foreach (var row in TextRow.Of(scan).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (term is null || row.Matches(_text, term))
            {
                keys.Add((row.Id, row.Effective, row.Created, sort == TransactionSortKey.Merchant ? row.MerchantSortKey(_text) : row.Description(_text)));
            }
        }

        // Same total order as the SQL path: text (direction as asked), date (same direction), newest created first, id.
        var byKey = descending
            ? keys.OrderByDescending(k => k.Key, TransactionTextQueries.TextOrder).ThenByDescending(k => k.Effective)
            : keys.OrderBy(k => k.Key, TransactionTextQueries.TextOrder).ThenBy(k => k.Effective);
        var pageIds = byKey.ThenByDescending(k => k.Created).ThenBy(k => k.Id.ToString("D"), StringComparer.Ordinal)
            .Skip(skip).Take(take).Select(k => k.Id).ToList();
        return await LoadInOrderAsync(pageIds, ct);
    }

    public async Task<int> CountMatchingAsync(
        AccountId? accountId = null,
        DateOnly? from = null,
        DateOnly? to = null,
        CancellationToken ct = default,
        bool everydayOnly = false,
        string? search = null,
        TransactionFilter? filter = null)
    {
        if (_text.Enabled && !string.IsNullOrWhiteSpace(search))
        {
            var term = TransactionTextQueries.Term(search);
            var count = 0;
            var query = await FilteredAsync(accountId, from, to, everydayOnly, null, ct, filter);
            await foreach (var row in TextRow.Of(query.Take(TransactionTextOptions.ScanLimit)).AsAsyncEnumerable().WithCancellation(ct))
            {
                if (row.Matches(_text, term))
                {
                    count++;
                }
            }

            return count;
        }

        return await (await FilteredAsync(accountId, from, to, everydayOnly, search, ct, filter)).CountAsync(ct);
    }

    private async Task<IQueryable<Transaction>> FilteredAsync(
        AccountId? accountId, DateOnly? from, DateOnly? to, bool everydayOnly, string? search, CancellationToken ct, TransactionFilter? filter = null)
    {
        var query = _db.Transactions.AsNoTracking();

        if (accountId.HasValue)
        {
            // Explicitly drilling into one account always shows it, even a hidden holding.
            query = query.Where(t => EF.Property<AccountId>(t, "AccountId") == accountId.Value);
        }
        else if (everydayOnly)
        {
            query = await ExcludeHiddenAsync(query, ct);
        }

        if (from.HasValue)
        {
            query = query.Where(t => t.EffectiveDate >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(t => t.EffectiveDate <= to.Value);
        }

        if (filter is { IsEmpty: false })
        {
            if (filter.CategoryId is { } categoryGuid)
            {
                var categoryId = CategoryId.From(categoryGuid);
                query = query.Where(t => t.CategoryId == categoryId);
            }

            if (filter.UncategorizedOnly)
            {
                query = query.Where(t => t.CategoryId == null);
            }

            if (filter.Status is { } status)
            {
                query = query.Where(t => t.Status == status);
            }

            if (filter.MinAmount is { } min)
            {
                query = query.Where(t => t.Amount.Amount >= min);
            }

            if (filter.MaxAmount is { } max)
            {
                query = query.Where(t => t.Amount.Amount <= max);
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            // ToLower() on the column is deliberate: EF translates it to SQL lower(); string.Contains(string, StringComparison) is not translatable.
#pragma warning disable CA1304, CA1311, CA1862, MA0011
            query = query.Where(t => t.Description.ToLower().Contains(term)
                || (t.MerchantName != null && t.MerchantName.ToLower().Contains(term))
                || (t.Notes != null && t.Notes.ToLower().Contains(term)));
#pragma warning restore CA1304, CA1311, CA1862, MA0011
        }

        return query;
    }

    /// <summary>
    /// Default (unfiltered) views leave out transactions of disabled accounts and of accounts the user hides
    /// (holdings / "hide transactions"). Selecting an account explicitly bypasses this.
    /// </summary>
    private async Task<IQueryable<Transaction>> ExcludeHiddenAsync(IQueryable<Transaction> query, CancellationToken ct)
    {
        var hidden = await _db.Accounts.AsNoTracking()
            .Where(a => !a.IsActive || a.HideTransactions || a.Mode == AccountMode.Holding)
            .Select(a => a.Id)
            .ToListAsync(ct);
        if (hidden.Count == 0)
        {
            return query;
        }

        var hiddenIds = hidden.Select(AccountId.From).ToList();
        return query.Where(t => !hiddenIds.Contains(EF.Property<AccountId>(t, "AccountId")));
    }

    public async Task<IReadOnlyList<Transaction>> ListForAccountsAsync(
        IReadOnlyCollection<AccountId> accountIds, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var disabled = await _db.Accounts.AsNoTracking().Where(a => !a.IsActive).Select(a => a.Id).ToListAsync(ct);
        var ids = accountIds.Where(i => !disabled.Contains(i.Value)).ToList();
        return await _db.Transactions.AsNoTracking()
            .Where(t => ids.Contains(EF.Property<AccountId>(t, "AccountId")))
            .Where(t => t.EffectiveDate >= from && t.EffectiveDate <= to)
            .OrderByDescending(t => t.EffectiveDate)
            .ThenByDescending(t => t.CreatedAt)
            .ToListAsync(ct);
    }

    public Task<int> CountAsync(CancellationToken ct = default) => _db.Transactions.CountAsync(ct);

    public async Task<IReadOnlyList<Transaction>> ListAllAsync(int max, CancellationToken ct = default)
        => await _db.Transactions.AsNoTracking()
            .OrderByDescending(t => t.EffectiveDate)
            .ThenByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .Take(max)
            .ToListAsync(ct);

    public async Task<HashSet<string>> GetExistingFingerprintsAsync(
        IEnumerable<string> fingerprints,
        CancellationToken ct = default)
    {
        var list = fingerprints.ToList();
        if (list.Count == 0)
        {
            return [];
        }

        // EF Core owned-entity navigation: Fingerprint.Value is mapped as a shadow-like owned column.
        // We query via EF.Property to reference the mapped column name.
        var existing = await _db.Transactions
            .Where(t => t.Fingerprint != null && list.Contains(t.Fingerprint.Value))
            .Select(t => t.Fingerprint!.Value)
            .ToListAsync(ct);

        // Rows that were merged away as duplicates stay "existing", so re-importing the same file cannot bring them back.
        var merged = await DuplicateStore.TombstonedAsync(_db, list, ct);
        merged.UnionWith(existing);
        return merged;
    }

    public async Task AddAsync(Transaction transaction, CancellationToken ct = default)
        => await _db.Transactions.AddAsync(transaction, ct);

    public async Task AddRangeAsync(IEnumerable<Transaction> transactions, CancellationToken ct = default)
        => await _db.Transactions.AddRangeAsync(transactions, ct);

    public Task SaveChangesAsync(CancellationToken ct = default)
        => _db.SaveChangesAsync(ct);
}
