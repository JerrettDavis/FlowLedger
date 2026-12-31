using System.Security.Cryptography;
using System.Text.Json;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations;
using FlowLedger.Application.Features.Transactions;
using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.QuickBooks;

internal sealed class QuickBooksExchange(FlowLedgerDbContext db, ITenantContext tenant, QuickBooksConnection connection,
    IHttpClientFactory clients, TimeProvider clock, IFingerprintProtector protector) : IQuickBooksExchange
{
    private sealed record Session(QuickBooksClient Client, string Realm, string Token, bool Sandbox, string HomeCurrency)
    {
        internal string Company => (Sandbox ? "sandbox:" : "production:") + Realm;
    }

    private async Task<Session> OpenAsync(HttpClient http, CancellationToken ct)
    {
        var (realm, token, sandbox) = await connection.AuthorizeAsync(ct);
        var client = new QuickBooksClient(http, sandbox);
        return new(client, realm, token, sandbox, await client.HomeCurrencyAsync(realm, token, ct));
    }

    private static async Task<BooksAccount[]> RemoteAsync(Session session, CancellationToken ct)
    {
        var rows = new List<BooksAccount>();
        await foreach (var row in session.Client.QueryAsync(session.Realm, session.Token, QuickBooksEntity.Account, null, null, ct))
        {
            if (!row.TryGetProperty("Active", out var active) || active.GetBoolean())
            {
                rows.Add(new(row.GetProperty("Id").GetString()!, row.GetProperty("FullyQualifiedName").GetString()!,
                    row.GetProperty("AccountType").GetString()!, BooksEntry.Ref(row, "CurrencyRef") ?? session.HomeCurrency));
            }
        }
        return rows.ToArray();
    }

    public async Task<BooksAccounts> AccountsAsync(CancellationToken ct)
    {
        using var http = clients.CreateClient(QuickBooksConnection.Purpose);
        var session = await OpenAsync(http, ct);
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.IsActive).ToListAsync(ct);
        return new(accounts.Where(a => !a.TransactionsHidden).Select(a => new BooksAccount(a.Id.ToString(), a.Name,
            a.AccountType.ToString(), a.CurrentBalance.Currency.Code)).ToArray(), await RemoteAsync(session, ct),
            await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.DisplayName, ct));
    }

    private sealed record Candidate(BooksRow Row, BooksEntry? Entry, Transaction? Local, QuickBooksLink? Link,
        QuickBooksEntity Entity, object? Payload, QuickBooksLink? Counterpart = null);

    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private async Task<List<Candidate>> ReviewAsync(Session session, BooksSelection s, CancellationToken ct)
    {
        if (s is null || s.Company != session.Company || s.From > s.Through || s.Through.DayNumber - s.From.DayNumber > 366)
        {
            throw new BooksValidationException("Check company and date range (up to one year).");
        }
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == s.Account && x.IsActive, ct);
        var chart = await RemoteAsync(session, ct);
        var bank = chart.SingleOrDefault(x => x.Id == s.Remote);
        if (account is null || account.TransactionsHidden || bank is null || bank.Type is not ("Bank" or "Credit Card")
            || (bank.Type == "Credit Card") != (account.AccountType == AccountType.CreditCard)
            || bank.Currency != account.CurrentBalance.Currency.Code)
        {
            throw new BooksValidationException("Select compatible accounts with matching currencies.");
        }
        var accountId = account.AccountId;
        var local = await db.Transactions.AsNoTracking().Where(t => t.AccountId == accountId &&
            (t.PostedDate ?? t.EffectiveDate) >= s.From && (t.PostedDate ?? t.EffectiveDate) <= s.Through &&
            (t.Status == TransactionStatus.Posted || t.Status == TransactionStatus.Matched || t.Status == TransactionStatus.Reconciled))
            .Take(TransactionQuota.ProcessingCap + 1).ToListAsync(ct);
        var remote = new List<BooksEntry>();
        foreach (var entity in Enum.GetValues<QuickBooksEntity>().Where(x => x != QuickBooksEntity.Account))
        {
            await foreach (var json in session.Client.QueryAsync(session.Realm, session.Token, entity, s.From, s.Through, ct))
            {
                if (BooksEntry.Read(entity, json, s.Remote) is { } entry)
                {
                    remote.Add(entry.Currency is null ? entry with { Currency = session.HomeCurrency } : entry);
                }
                if (remote.Count > TransactionQuota.ProcessingCap)
                {
                    throw new BooksValidationException("Shorten the date range.");
                }
            }
        }
        if (local.Count > TransactionQuota.ProcessingCap)
        {
            throw new BooksValidationException("Shorten the date range.");
        }
        var links = await db.Set<QuickBooksLink>().Where(x => x.Company == session.Company &&
            (x.RemoteAccount == s.Remote || x.AccountId == s.Account)).ToListAsync(ct);
        var byLocal = links.ToDictionary(x => x.TransactionId);
        var byRemote = links.Where(x => x.RemoteAccount == s.Remote && x.RemoteId != null)
            .ToDictionary(x => (x.Entity, x.RemoteId));
        var result = new List<Candidate>();
        static decimal Signed(Transaction t) => t.Direction == TransactionDirection.Credit ? t.Amount.Amount : -t.Amount.Amount;
        const string duplicate = "Possible duplicate (same date and amount)";
        if (!s.Export)
        {
            var categoryIds = await db.Categories.Select(c => c.Id).ToListAsync(ct);
            var categoryMap = (s.Categories ?? []).Where(x => categoryIds.Contains(x.Key) && !string.IsNullOrEmpty(x.Value))
                .ToLookup(x => x.Value, x => x.Key);
            var existing = local.ToLookup(t => (t.PostedDate ?? t.EffectiveDate, Signed(t)));
            foreach (var e in remote)
            {
                if (byRemote.ContainsKey((e.Entity.ToString(), e.Id)))
                {
                    continue;
                }
                var error = e.Currency != bank.Currency ? "Currency mismatch" : e.Description.Length > 500 ? "Description exceeds 500 characters" : null;
                var splitWarning = e.Parts.Length > 0 && (e.Parts.Sum(p => p.Amount) != Math.Abs(e.Amount) ||
                    e.Parts.Any(p => p.Amount <= 0 || p.Note?.Length > 500)) ? "Complex split will import as a single total" : null;
                var warning = error ?? (existing.Contains((e.Date, e.Amount)) ? duplicate : splitWarning);
                if (e.Parts.Any(p => p.Account != null && categoryMap[p.Account].Count() > 1))
                {
                    error = warning = "Map each QuickBooks account to only one category";
                }
                var matches = existing[(e.Date, e.Amount)].Where(t => t.Amount.Currency.Code == e.Currency &&
                    (!byLocal.TryGetValue(t.Id, out var pending) || (pending.RemoteId is null &&
                        pending.RemoteAccount == s.Remote && pending.Entity == e.Entity.ToString())))
                    .OrderBy(t => t.Id).ToDictionary(t => t.Id, t => byLocal.ContainsKey(t.Id)
                        ? $"Unconfirmed export · {t.Description}" : t.Description);
                result.Add(new(new(Hash(new { s, e, warning, matches }), e.Date, e.Amount, e.Description, warning, error is null, matches),
                    e, null, null, e.Entity, null));
            }
            return result;
        }
        var transferIds = local.Where(t => t.TransferLinkId.HasValue).Select(t => t.TransferLinkId).Distinct().ToArray();
        var peers = await db.Transactions.AsNoTracking().Where(t => t.AccountId != accountId &&
            t.TransferLinkId != null && transferIds.Contains(t.TransferLinkId)).ToListAsync(ct);
        var pairs = peers.ToLookup(t => t.TransferLinkId);
        var peerIds = peers.Select(t => t.Id).ToArray();
        var reservations = await db.Set<QuickBooksLink>().Where(x => x.Company == session.Company && peerIds.Contains(x.TransactionId))
            .ToDictionaryAsync(x => x.TransactionId, ct);
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.IsActive).ToDictionaryAsync(a => a.Id, ct);
        var posted = remote.Select(e => (e.Date, e.Amount)).ToHashSet();
        foreach (var t in local)
        {
            if (byLocal.TryGetValue(t.Id, out var link) && link.RemoteId != null)
            {
                continue;
            }
            var date = t.PostedDate ?? t.EffectiveDate;
            var amount = Signed(t);
            var card = bank.Type == "Credit Card";
            var income = amount > 0 && !card;
            string? error = bank.Currency != session.HomeCurrency ? "Foreign-currency export needs an exchange rate" :
                t.Amount.Currency.Code != bank.Currency ? "Currency mismatch" :
                amount == 0 || decimal.Round(amount, 2) != amount || t.Splits.Any(x => decimal.Round(x.Amount.Amount, 2) != x.Amount.Amount)
                    ? "Invalid amount for QuickBooks" : null;
            string Offset(Guid? category)
            {
                var mapped = category.HasValue ? s.Categories?.GetValueOrDefault(category.Value) : null;
                var target = string.IsNullOrEmpty(mapped) ? (income ? s.Income : s.Expense) : mapped;
                var offset = chart.SingleOrDefault(x => x.Id == target);
                if (offset is null || !(income ? offset.Type is "Income" or "Other Income" :
                    offset.Type is "Expense" or "Other Expense" or "Cost of Goods Sold"))
                {
                    error = "Select a compatible offset account for every line";
                }
                return target ?? "";
            }

            QuickBooksEntity entity;
            object payload;
            QuickBooksLink? counterpart = null;
            var description = t.Description;
            if (t.TransferLinkId.HasValue)
            {
                var pair = pairs[t.TransferLinkId].ToArray();
                var peer = pair.Length == 1 ? pair[0] : null;
                var destination = peer is null ? null : accounts.GetValueOrDefault(peer.AccountId.Value);
                var target = destination is null ? null : s.Transfers?.GetValueOrDefault(destination.Id);
                var other = chart.SingleOrDefault(x => x.Id == target);
                entity = QuickBooksEntity.Transfer;
                payload = BooksEntry.Transfer(t, s.Remote, target ?? "");
                if (amount > 0)
                {
                    error = "Export from the outgoing account";
                }
                else if (peer is null || destination is null || destination.TransactionsHidden || Signed(peer) != -amount ||
                    peer.Amount.Currency != t.Amount.Currency || peer.Splits.Count != 0 || t.Splits.Count != 0 ||
                    peer.Status is not (TransactionStatus.Posted or TransactionStatus.Matched or TransactionStatus.Reconciled))
                {
                    error = "Transfer needs two matching posted legs";
                }
                else if (other is null || other.Id == bank.Id || other.Currency != bank.Currency ||
                    other.Type is not ("Bank" or "Credit Card") || (other.Type == "Credit Card") != (destination.AccountType == AccountType.CreditCard))
                {
                    error = $"Map the destination account for {destination.Name}";
                }
                else
                {
                    description = $"{description} → {other.Name}";
                    if (reservations.TryGetValue(peer.Id, out counterpart))
                    {
                        if (link is null || counterpart.RemoteId != null || counterpart.PayloadHash != Hash(payload))
                        {
                            error = "Destination already linked or reserved";
                        }
                    }
                    else
                    {
                        counterpart = new QuickBooksLink
                        {
                            TenantId = tenant.TenantId,
                            Company = session.Company,
                            AccountId = destination.Id,
                            RemoteAccount = other.Id,
                            TransactionId = peer.Id,
                            Entity = entity.ToString(),
                            PayloadHash = Hash(payload)
                        };
                    }
                }
            }
            else
            {
                (entity, payload) = BooksEntry.Write(t, s.Remote, Offset, card);
                if (t.Splits.Count != 0)
                {
                    description = $"{description} ({t.Splits.Count} lines)";
                }
            }
            if (link != null && (link.PayloadHash != Hash(payload) || link.RemoteAccount != s.Remote))
            {
                error = "Retry with the original transaction and mapping";
            }
            if (link != null && posted.Contains((date, amount)))
            {
                error = "Unconfirmed export. Use the import preview to link the existing entry before retrying.";
            }
            var warning = error ?? (posted.Contains((date, amount)) ? duplicate : null);
            result.Add(new(new(Hash(new { s, t.Id, payload, warning, peerId = counterpart?.TransactionId }), date, amount, description, warning, error is null),
                null, t, link, entity, payload, counterpart));
        }
        return result;
    }

    public async Task<BooksRow[]> PreviewAsync(BooksSelection selection, CancellationToken ct)
    {
        using var http = clients.CreateClient(QuickBooksConnection.Purpose);
        return (await ReviewAsync(await OpenAsync(http, ct), selection, ct)).Select(x => x.Row).ToArray();
    }

    public async Task<BooksResult> ApplyAsync(BooksApply request, CancellationToken ct)
    {
        if (request.Keys is not { Length: > 0 and <= 500 })
        {
            throw new BooksValidationException("Select between 1 and 500 entries.");
        }
        using var http = clients.CreateClient(QuickBooksConnection.Purpose);
        var session = await OpenAsync(http, ct);
        var s = request.Selection;
        var keys = request.Keys.ToHashSet(StringComparer.Ordinal);
        var selected = (await ReviewAsync(session, s, ct)).Where(x => x.Row.Allowed && keys.Contains(x.Row.Key)).ToArray();
        if (request.Match is { } match)
        {
            if (s.Export || keys.Count != 1 || selected.Length != 1 || selected[0].Row.Matches?.ContainsKey(match) != true)
            {
                return new(0, keys.Count);
            }
            var entry = selected[0].Entry!;
            var reservation = await db.Set<QuickBooksLink>().SingleOrDefaultAsync(x => x.Company == session.Company && x.TransactionId == match, ct);
            if (reservation != null)
            {
                if (reservation.RemoteId != null || reservation.RemoteAccount != s.Remote || reservation.Entity != entry.Entity.ToString())
                {
                    return new(0, 1);
                }
                if (entry.Entity == QuickBooksEntity.Transfer)
                {
                    var transfer = await db.Transactions.Where(x => x.Id == match).Select(x => x.TransferLinkId).SingleAsync(ct);
                    if (transfer is null || entry.OtherAccount is null)
                    {
                        return new(0, 1);
                    }
                    var opposite = db.Transactions.Where(x => x.TransferLinkId == transfer && x.Id != match).Select(x => x.Id);
                    var peer = await db.Set<QuickBooksLink>().SingleOrDefaultAsync(x => x.Company == session.Company &&
                        x.RemoteAccount == entry.OtherAccount && x.PayloadHash == reservation.PayloadHash &&
                        x.RemoteId == null && opposite.Contains(x.TransactionId), ct);
                    if (peer is null)
                    {
                        return new(0, 1);
                    }
                    peer.RemoteId = entry.Id;
                }
                reservation.RemoteId = entry.Id;
                await db.SaveChangesAsync(ct);
                return new(1, 0);
            }
            db.Add(new QuickBooksLink
            {
                TenantId = tenant.TenantId,
                Company = session.Company,
                AccountId = s.Account,
                RemoteAccount = s.Remote,
                TransactionId = match,
                Entity = entry.Entity.ToString(),
                RemoteId = entry.Id
            });
            await db.SaveChangesAsync(ct);
            return new(1, 0);
        }
        if (!s.Export)
        {
            TransactionQuota.EnsureRoom(await db.Transactions.CountAsync(ct), selected.Length);
        }
        var valid = !s.Export && s.Categories is { Count: > 0 } ? await db.Categories.Select(c => c.Id).ToListAsync(ct) : [];
        var map = (s.Categories ?? []).Where(x => valid.Contains(x.Key) && !string.IsNullOrEmpty(x.Value))
            .ToLookup(x => x.Value, x => x.Key);
        var confirmed = 0;
        foreach (var item in selected)
        {
            var tx = item.Local;
            if (item.Entry is { } e)
            {
                var account = AccountId.From(s.Account);
                var raw = TransactionFingerprint.FromRawDescription(account, e.Date, Math.Abs(e.Amount), e.Description,
                    providerTransactionId: $"qbo:{session.Company}:{e.Entity}:{e.Id}");
                tx = Transaction.RecordActual(TenantId.From(tenant.TenantId), account, new Money(Math.Abs(e.Amount), e.Currency!),
                    e.Amount > 0 ? TransactionDirection.Credit : TransactionDirection.Debit, e.Description, e.Date, e.Date,
                    TransactionSource.ApiImport, clock, TransactionFingerprint.FromStored(protector.Stored(tenant.TenantId, raw.Value)));
                if (e.Entity is QuickBooksEntity.Transfer or QuickBooksEntity.CreditCardPaymentTxn)
                {
                    // Stable across separate imports of the two accounts, scoped to this tenant and realm.
                    tx.LinkTransfer(new Guid(Convert.FromHexString(Hash(new { tenant.TenantId, session.Company, e.Entity, e.Id })[..32])));
                }
                if (e.Parts.Length > 1 && e.Parts.Sum(p => p.Amount) == Math.Abs(e.Amount) &&
                    e.Parts.All(p => p.Amount > 0 && (p.Note?.Length ?? 0) <= 500))
                {
                    tx.SetSplits(e.Parts.Select(p => new TransactionSplit(new Money(p.Amount, e.Currency!),
                        p.Account != null && map.Contains(p.Account) ? CategoryId.From(map[p.Account].Single()) : null, p.Note)));
                }
                db.Transactions.Add(tx);
            }
            var link = item.Link ?? new QuickBooksLink
            {
                TenantId = tenant.TenantId,
                Company = session.Company,
                AccountId = s.Account,
                RemoteAccount = s.Remote,
                TransactionId = tx!.Id,
                Entity = item.Entity.ToString(),
                RemoteId = item.Entry?.Id,
                PayloadHash = item.Payload is null ? null : Hash(item.Payload)
            };
            if (item.Link is null)
            {
                db.Add(link);
            }
            if (item.Payload != null)
            {
                if (item.Counterpart is { } peer && db.Entry(peer).State == EntityState.Detached)
                {
                    db.Add(peer);
                }
                // Commit the request ID before posting so an ambiguous network failure can be retried safely.
                await db.SaveChangesAsync(ct);
                try
                {
                    link.RemoteId = await session.Client.CreateAsync(session.Realm, session.Token, item.Entity, item.Payload, link.Id, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or KeyNotFoundException)
                {
                    return new(confirmed, keys.Count - selected.Length, selected.Length - confirmed);
                }
                if (item.Counterpart is { } other)
                {
                    other.RemoteId = link.RemoteId;
                }
                await db.SaveChangesAsync(ct);
                confirmed++;
            }
        }
        await db.SaveChangesAsync(ct);
        return new(selected.Length, keys.Count - selected.Length);
    }
}
