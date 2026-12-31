using System.Text.Json;
using FlowLedger.Infrastructure.QuickBooks;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Sync;

public sealed class QuickBooksEntryTests
{
    [Theory]
    [InlineData("Purchase", """{"AccountRef":{"value":"1"},"TotalAmt":30}""", -30)]
    [InlineData("Purchase", """{"AccountRef":{"value":"1"},"Credit":true,"TotalAmt":30}""", 30)]
    [InlineData("BillPayment", """{"CheckPayment":{"BankAccountRef":{"value":"1"}},"TotalAmt":50}""", -50)]
    [InlineData("CreditCardPaymentTxn", """{"BankAccountRef":{"value":"1"},"CreditCardAccountRef":{"value":"2"},"Amount":50}""", -50)]
    [InlineData("CreditCardPaymentTxn", """{"BankAccountRef":{"value":"2"},"CreditCardAccountRef":{"value":"1"},"Amount":50}""", 50)]
    [InlineData("Transfer", """{"FromAccountRef":{"value":"1"},"ToAccountRef":{"value":"2"},"Amount":10}""", -10)]
    [InlineData("Transfer", """{"FromAccountRef":{"value":"2"},"ToAccountRef":{"value":"1"},"Amount":10}""", 10)]
    [InlineData("RefundReceipt", """{"DepositToAccountRef":{"value":"1"},"TotalAmt":12}""", -12)]
    [InlineData("Payment", """{"DepositToAccountRef":{"value":"1"},"TotalAmt":12}""", 12)]
    [InlineData("SalesReceipt", """{"DepositToAccountRef":{"value":"1"},"TotalAmt":12}""", 12)]
    [InlineData("JournalEntry", """{"Line":[{"Amount":17,"JournalEntryLineDetail":{"PostingType":"Debit","AccountRef":{"value":"1"}}},{"Amount":3,"JournalEntryLineDetail":{"PostingType":"Credit","AccountRef":{"value":"1"}}}]}""", 14)]
    public void ReadsOnlyTheSelectedAccountWithCashFlowSign(string type, string fields, int expected)
    {
        var json = JsonSerializer.Deserialize<JsonElement>("""{"Id":"22","TxnDate":"2026-02-03",""" + fields[1..]);
        var entity = Enum.Parse<QuickBooksEntity>(type);
        BooksEntry.Read(entity, json, "1")!.Amount.Should().Be(expected);
        BooksEntry.Read(entity, json, "3").Should().BeNull();
    }
}
