namespace FlowLedger.Application.Features.Integrations;

internal sealed record BooksAccount(string Id, string Name, string Type, string? Currency);
internal sealed record BooksAccounts(BooksAccount[] Local, BooksAccount[] Remote, Dictionary<Guid, string> Categories);
internal sealed record BooksSelection(Guid Account, string Remote, DateOnly From, DateOnly Through, bool Export,
    string? Expense, string? Income, string Company, Dictionary<Guid, string>? Categories = null, Dictionary<Guid, string>? Transfers = null);
internal sealed record BooksRow(string Key, DateOnly Date, decimal Amount, string Description, string? Warning, bool Allowed, Dictionary<Guid, string>? Matches = null);
internal sealed record BooksApply(BooksSelection Selection, string[] Keys, Guid? Match = null);
internal sealed record BooksResult(int Completed, int Skipped, int Unconfirmed = 0);

internal interface IQuickBooksExchange
{
    Task<BooksAccounts> AccountsAsync(CancellationToken ct);
    Task<BooksRow[]> PreviewAsync(BooksSelection selection, CancellationToken ct);
    Task<BooksResult> ApplyAsync(BooksApply request, CancellationToken ct);
}

internal sealed class BooksValidationException(string message) : Exception(message);
internal sealed class BooksConnectionException(string message) : Exception(message);
