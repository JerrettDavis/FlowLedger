namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    internal sealed record BooksStatus(bool Enabled, string? Company, bool Sandbox, bool CanConfigure = false, bool NeedsEncryption = false, bool Personal = false);
    private sealed record BooksRedirect(Uri Url);
    private const string BooksPath = "/api/integrations/quickbooks/";

    internal Task<BooksStatus?> BooksStatusAsync(CancellationToken ct = default) =>
        _http.GetFromJsonAsync<BooksStatus>(BooksPath + "status", JsonOptions, ct);

    internal async Task ConfigureBooksAsync(string clientId, string clientSecret, string redirectUri, bool sandbox, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(BooksPath + "setup", new { clientId, clientSecret, redirectUri, sandbox }, ct);
        await CheckBooksAsync(response, ct);
    }

    internal async Task<Uri> BeginBooksAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(BooksPath + "connect", null, ct);
        await CheckBooksAsync(response, ct);
        var result = await response.Content.ReadFromJsonAsync<BooksRedirect>(JsonOptions, ct);
        return result?.Url is { Scheme: "https", Host: "appcenter.intuit.com" } url
            ? url : throw new HttpRequestException("Invalid Intuit redirect.");
    }

    internal async Task<bool> CompleteBooksAsync(string state, string code, string realmId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(BooksPath + "callback", new { state, code, realmId }, JsonOptions, ct);
        return response.IsSuccessStatusCode;
    }

    internal async Task DisconnectBooksAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(BooksPath + "disconnect", null, ct);
        await CheckBooksAsync(response, ct);
    }
    internal sealed record BooksAccount(string Id, string Name, string Type, string? Currency);
    internal sealed record BooksAccounts(BooksAccount[] Local, BooksAccount[] Remote, Dictionary<Guid, string> Categories);
    internal sealed record BooksSelection(Guid Account, string Remote, DateOnly From, DateOnly Through, bool Export,
        string? Expense, string? Income, string Company, Dictionary<Guid, string>? Categories = null, Dictionary<Guid, string>? Transfers = null);
    internal sealed record BooksRow(string Key, DateOnly Date, decimal Amount, string Description, string? Warning, bool Allowed, Dictionary<Guid, string>? Matches = null);
    internal sealed record BooksResult(int Completed, int Skipped, int Unconfirmed = 0);

    internal async Task<BooksAccounts?> BooksAccountsAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(BooksPath + "accounts", ct);
        await CheckBooksAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<BooksAccounts>(JsonOptions, ct);
    }

    internal async Task<BooksRow[]> PreviewBooksAsync(BooksSelection selection, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(BooksPath + "preview", selection, ct);
        await CheckBooksAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<BooksRow[]>(JsonOptions, ct) ?? [];
    }

    internal async Task<BooksResult> ApplyBooksAsync(BooksSelection selection, string[] keys, Guid? match = null, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(BooksPath + "apply", new { selection, keys, match }, ct);
        await CheckBooksAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<BooksResult>(JsonOptions, ct) ?? throw new HttpRequestException();
    }

    internal sealed class BooksProblem(string message) : HttpRequestException(message);

    private static async Task CheckBooksAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            if (problem.TryGetProperty("title", out var title) && title.GetString() is { Length: > 0 } message)
            {
                throw new BooksProblem(message);
            }
        }
        response.EnsureSuccessStatusCode();
    }
}
