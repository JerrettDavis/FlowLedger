namespace FlowLedger.Application.Features.Users;

internal sealed record BridgeSelection(Guid PreviewId, string[] Accounts, DateOnly From);
internal sealed record BridgeAccount(string Id, string Name);
internal sealed record BridgePreview(Guid PreviewId, IReadOnlyList<BridgeAccount> Accounts);

internal interface IBridgeSharing
{
    Task<BridgePreview?> PreviewAsync(Guid? acting, string credential, CancellationToken ct);
    Task<LinkOutcome> ApplyAsync(Guid? acting, BridgeSelection choice, Guid? joining, string? code, CancellationToken ct);
}
