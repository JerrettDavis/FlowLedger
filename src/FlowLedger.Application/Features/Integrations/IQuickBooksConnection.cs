namespace FlowLedger.Application.Features.Integrations;

internal sealed record QuickBooksStatus(bool Enabled, string? Company, bool Sandbox, bool CanConfigure = false, bool NeedsEncryption = false, bool Personal = false);
internal sealed record QuickBooksSetup(string ClientId, string ClientSecret, string RedirectUri, bool Sandbox);
internal sealed record QuickBooksCallback(string State, string Code, string RealmId);

internal interface IQuickBooksConnection
{
    Task<QuickBooksStatus> StatusAsync(CancellationToken ct);
    Task ConfigureAsync(QuickBooksSetup setup, CancellationToken ct);
    Task<Uri> BeginAsync(CancellationToken ct);
    Task<bool> CompleteAsync(QuickBooksCallback callback, CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
}
