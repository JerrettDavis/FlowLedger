using System.Globalization;
using System.Text.Json;
using FlowLedger.Domain.Aggregates;


namespace FlowLedger.Infrastructure.QuickBooks;

internal sealed record BooksEntry(string Id, QuickBooksEntity Entity, DateOnly Date, decimal Amount, string Description, string? Currency)
{
    internal sealed record Part(decimal Amount, string? Account, string? Note);
    internal string? OtherAccount { get; init; }
    internal Part[] Parts { get; init; } = [];

    private static Part[] ReadParts(JsonElement row, QuickBooksEntity entity)
    {
        if (entity is not (QuickBooksEntity.Purchase or QuickBooksEntity.Deposit) ||
            !row.TryGetProperty("Line", out var lines) || lines.GetArrayLength() < 2)
        {
            return [];
        }
        var parts = new List<Part>();
        foreach (var line in lines.EnumerateArray())
        {
            if (!line.TryGetProperty(nameof(Amount), out var amount))
            {
                continue;
            }
            var account = line.TryGetProperty(entity == QuickBooksEntity.Deposit ? "DepositLineDetail" : "AccountBasedExpenseLineDetail", out var detail)
                ? Ref(detail, "AccountRef") : null;
            parts.Add(new(amount.GetDecimal(), account, line.TryGetProperty(nameof(Description), out var note) ? note.GetString() : null));
        }
        return parts.ToArray();
    }

    internal static string? Ref(JsonElement row, string name, string field = "value") =>
        row.TryGetProperty(name, out var reference) && reference.TryGetProperty(field, out var value) ? value.GetString() : null;

    internal static BooksEntry? Read(QuickBooksEntity entity, JsonElement row, string account)
    {
        bool Matches(string name) => Ref(row, name) == account;
        bool Nested(string parent, string name) => row.TryGetProperty(parent, out var child) && Ref(child, name) == account;
        decimal Total() => row.GetProperty("TotalAmt").GetDecimal();
        decimal amount = entity switch
        {
            QuickBooksEntity.Purchase when Matches("AccountRef") =>
                row.TryGetProperty("Credit", out var credit) && credit.GetBoolean() ? Total() : -Total(),
            QuickBooksEntity.Deposit or QuickBooksEntity.Payment or QuickBooksEntity.SalesReceipt when Matches("DepositToAccountRef") => Total(),
            QuickBooksEntity.RefundReceipt when Matches("DepositToAccountRef") => -Total(),
            QuickBooksEntity.Transfer when Matches("FromAccountRef") => -row.GetProperty(nameof(Amount)).GetDecimal(),
            QuickBooksEntity.Transfer when Matches("ToAccountRef") => row.GetProperty(nameof(Amount)).GetDecimal(),
            QuickBooksEntity.CreditCardPaymentTxn when Matches("BankAccountRef") => -row.GetProperty(nameof(Amount)).GetDecimal(),
            QuickBooksEntity.CreditCardPaymentTxn when Matches("CreditCardAccountRef") => row.GetProperty(nameof(Amount)).GetDecimal(),
            QuickBooksEntity.BillPayment when Nested("CheckPayment", "BankAccountRef") || Nested("CreditCardPayment", "CCAccountRef") => -Total(),
            QuickBooksEntity.JournalEntry => JournalAmount(row, account),
            _ => 0m
        };
        if (amount == 0)
        {
            return null;
        }
        var id = row.GetProperty(nameof(Id)).GetString();
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidDataException("Missing QuickBooks transaction ID.");
        }
        var description = row.TryGetProperty("PrivateNote", out var note) ? note.GetString() : null;
        if (string.IsNullOrWhiteSpace(description))
        {
            description = Ref(row, "EntityRef", "name") ?? Ref(row, "CustomerRef", "name") ?? Ref(row, "VendorRef", "name");
        }
        var date = DateOnly.ParseExact(row.GetProperty("TxnDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new(id, entity, date, amount, string.IsNullOrWhiteSpace(description) ? $"{entity} #{id}" : description, Ref(row, "CurrencyRef"))
        {
            OtherAccount = entity == QuickBooksEntity.Transfer ? Ref(row, amount < 0 ? "ToAccountRef" : "FromAccountRef") : null,
            Parts = ReadParts(row, entity)
        };
    }

    private static decimal JournalAmount(JsonElement row, string account)
    {
        decimal amount = 0;
        foreach (var line in row.GetProperty("Line").EnumerateArray())
        {
            if (line.TryGetProperty("JournalEntryLineDetail", out var detail) && Ref(detail, "AccountRef") == account)
            {
                amount += line.GetProperty(nameof(Amount)).GetDecimal() * (detail.GetProperty("PostingType").GetString() switch
                {
                    "Debit" => 1,
                    "Credit" => -1,
                    _ => throw new InvalidDataException("Unknown journal posting type.")
                });
            }
        }
        return amount;
    }

    internal static object Transfer(Transaction tx, string from, string to) => new
    {
        TxnDate = (tx.PostedDate ?? tx.EffectiveDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        PrivateNote = tx.Description,
        FromAccountRef = new { value = from },
        ToAccountRef = new { value = to },
        Amount = tx.Amount.Amount
    };

    internal static (QuickBooksEntity Entity, object Payload) Write(Transaction tx, string account,
        Func<Guid?, string> offset, bool card)
    {
        var date = (tx.PostedDate ?? tx.EffectiveDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var amount = tx.Amount.Amount;
        var description = tx.Description;
        var credit = tx.Direction == TransactionDirection.Credit;
        var parts = tx.Splits.Select(x => (Amount: x.Amount.Amount, Description: x.Notes ?? description,
            Offset: offset(x.CategoryId?.Value))).ToList();
        if (parts.Count == 0)
        {
            parts.Add((amount, description, offset(tx.CategoryId?.Value)));
        }
        if (credit && !card)
        {
            return (QuickBooksEntity.Deposit, new
            {
                TxnDate = date,
                PrivateNote = description,
                DepositToAccountRef = new { value = account },
                Line = parts.Select(p => new
                {
                    p.Amount,
                    p.Description,
                    DetailType = "DepositLineDetail",
                    DepositLineDetail = new { AccountRef = new { value = p.Offset } }
                }).ToArray()
            });
        }
        return (QuickBooksEntity.Purchase, new
        {
            TxnDate = date,
            PrivateNote = description,
            AccountRef = new { value = account },
            PaymentType = card ? "CreditCard" : "Cash",
            Credit = credit,
            TotalAmt = amount,
            Line = parts.Select(p => new
            {
                p.Amount,
                p.Description,
                DetailType = "AccountBasedExpenseLineDetail",
                AccountBasedExpenseLineDetail = new { AccountRef = new { value = p.Offset } }
            }).ToArray()
        });
    }
}
