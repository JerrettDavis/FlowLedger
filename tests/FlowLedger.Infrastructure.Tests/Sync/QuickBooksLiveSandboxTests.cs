using FlowLedger.Domain.Aggregates;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.QuickBooks;
using FlowLedger.TestSupport;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Sync;

public sealed class QuickBooksLiveSandboxTests
{
    private static DateOnly SandboxDate => Environment.GetEnvironmentVariable("QBO_SANDBOX_DATE") is { Length: > 0 } date
        ? DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : TestClock.Today;

    private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Set {name} to run this sandbox test.");

    [LiveFact("QBO_SANDBOX_ACCESS_TOKEN")]
    public async Task ReadCompanyChartAndEverySupportedTransactionQuery()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var client = new QuickBooksClient(http, sandbox: true);
        var token = Required("QBO_SANDBOX_ACCESS_TOKEN");
        var realm = Required("QBO_SANDBOX_REALM");
        var today = SandboxDate;
        (await client.HomeCurrencyAsync(realm, token, default)).Should().HaveLength(3);
        var accounts = new List<string>();
        await foreach (var account in client.QueryAsync(realm, token, QuickBooksEntity.Account, null, null, default))
        {
            if (account.GetProperty("AccountType").GetString() is "Bank" or "Credit Card")
            {
                accounts.Add(account.GetProperty("Id").GetString()!);
            }
        }
        accounts.Should().NotBeEmpty();
        foreach (var entity in Enum.GetValues<QuickBooksEntity>().Where(x => x != QuickBooksEntity.Account))
        {
            await foreach (var row in client.QueryAsync(realm, token, entity, today.AddDays(-30), today, default))
            {
                foreach (var account in accounts)
                {
                    _ = BooksEntry.Read(entity, row, account);
                }
            }
        }
    }

    // Explicit manual opt-in. A successful run leaves one marked one-cent expense in the disposable sandbox.
    [LiveFact("QBO_SANDBOX_WRITE")]
    public async Task ExportOneExpenseAndReadItBack()
    {
        Required("QBO_SANDBOX_WRITE").Should().Be("create-test-expense");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var client = new QuickBooksClient(http, sandbox: true);
        var token = Required("QBO_SANDBOX_ACCESS_TOKEN");
        var realm = Required("QBO_SANDBOX_REALM");
        var bank = Required("QBO_SANDBOX_BANK");
        var expense = Required("QBO_SANDBOX_EXPENSE");
        var home = await client.HomeCurrencyAsync(realm, token, default);
        var date = SandboxDate;
        var request = Guid.NewGuid();
        var note = $"FlowLedger sandbox {request:N}";
        var tx = Transaction.RecordActual(TenantId.From(Guid.NewGuid()), AccountId.From(Guid.NewGuid()),
            new Money(0.01m, home), TransactionDirection.Debit, note, date, date, TransactionSource.Manual, TestClock.Provider);
        var (entity, payload) = BooksEntry.Write(tx, bank, _ => expense, false);
        var id = await client.CreateAsync(realm, token, entity, payload, request, default);
        var found = 0;
        await foreach (var row in client.QueryAsync(realm, token, entity, date, date, default))
        {
            if (row.GetProperty("Id").GetString() == id)
            {
                var entry = BooksEntry.Read(entity, row, bank);
                entry.Should().NotBeNull();
                entry!.Amount.Should().Be(-0.01m);
                entry.Description.Should().Be(note);
                entry.Date.Should().Be(date);
                found++;
            }
        }
        found.Should().Be(1);
    }
}
