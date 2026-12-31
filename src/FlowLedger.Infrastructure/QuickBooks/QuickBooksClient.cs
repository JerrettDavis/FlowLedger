using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace FlowLedger.Infrastructure.QuickBooks;

internal enum QuickBooksEntity
{
    Account, Purchase, Deposit, Transfer, JournalEntry, Payment, BillPayment, SalesReceipt, RefundReceipt, CreditCardPaymentTxn
}

internal sealed class QuickBooksClient(HttpClient http, bool sandbox)
{
    private readonly string _host = sandbox ? "sandbox-quickbooks.api.intuit.com" : "quickbooks.api.intuit.com";

    internal async Task<string> HomeCurrencyAsync(string realm, string token, CancellationToken ct)
    {
        var root = await SendAsync(realm, token, "preferences?", null, ct);
        var prefs = root.GetProperty("Preferences").GetProperty("CurrencyPrefs");
        var home = BooksEntry.Ref(prefs, "HomeCurrency");
        return home is { Length: 3 } && home.All(char.IsAsciiLetterUpper)
            ? home : throw new InvalidDataException("QuickBooks did not report a valid home currency.");
    }

    internal async IAsyncEnumerable<JsonElement> QueryAsync(string realm, string token, QuickBooksEntity entity,
        DateOnly? from, DateOnly? through, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Enum.IsDefined(entity))
        {
            throw new ArgumentOutOfRangeException(nameof(entity));
        }
        var conditions = new List<string>();
        if (entity != QuickBooksEntity.Account)
        {
            if (from.HasValue)
            {
                conditions.Add(FormattableString.Invariant($"TxnDate >= '{from:yyyy-MM-dd}'"));
            }
            if (through.HasValue)
            {
                conditions.Add(FormattableString.Invariant($"TxnDate <= '{through:yyyy-MM-dd}'"));
            }
        }
        var filter = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        const int limit = 500;
        for (var start = 1; ; start += limit)
        {
            var query = FormattableString.Invariant($"SELECT * FROM {entity}{filter} STARTPOSITION {start} MAXRESULTS {limit}");
            var root = await SendAsync(realm, token, "query?query=" + Uri.EscapeDataString(query), null, ct);
            var result = root.GetProperty("QueryResponse");
            if (!result.TryGetProperty(entity.ToString(), out var rows))
            {
                if (result.TryGetProperty("totalCount", out var count) && count.GetInt32() > 0)
                {
                    throw new InvalidDataException("QuickBooks omitted the requested records.");
                }
                yield break;
            }
            foreach (var row in rows.EnumerateArray())
            {
                yield return row;
            }
            if (rows.GetArrayLength() < limit)
            {
                yield break;
            }
        }
    }

    internal async Task<string> CreateAsync(string realm, string token, QuickBooksEntity entity,
        object payload, Guid requestId, CancellationToken ct)
    {
        if (entity is not (QuickBooksEntity.Purchase or QuickBooksEntity.Deposit or QuickBooksEntity.Transfer or QuickBooksEntity.JournalEntry))
        {
            throw new ArgumentOutOfRangeException(nameof(entity));
        }
        ArgumentOutOfRangeException.ThrowIfEqual(requestId, Guid.Empty);
        var path = entity.ToString().ToLowerInvariant() + "?requestid=" + requestId.ToString("N", CultureInfo.InvariantCulture);
        var root = await SendAsync(realm, token, path, payload, ct);
        var id = root.GetProperty(entity.ToString()).GetProperty("Id").GetString();
        return !string.IsNullOrWhiteSpace(id) ? id : throw new InvalidDataException("Missing QuickBooks transaction ID.");
    }

    private async Task<JsonElement> SendAsync(string realm, string token, string path, object? payload, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(realm) || !realm.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("Invalid QuickBooks company ID.", nameof(realm));
        }
        var separator = path.EndsWith('?') ? "" : "&";
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post,
            new Uri($"https://{_host}/v3/company/{realm}/{path}{separator}minorversion=75"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonSerializerOptions.Default);
        }
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (root.TryGetProperty("Fault", out _))
        {
            throw new InvalidDataException("QuickBooks rejected the request.");
        }
        return root;
    }
}

