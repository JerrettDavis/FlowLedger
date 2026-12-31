namespace FlowLedger.Infrastructure.Persistence.Entities;

internal sealed class QuickBooksLink
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid TenantId { get; init; }
    public required string Company { get; init; }
    public required Guid AccountId { get; init; }
    public required string RemoteAccount { get; init; }
    public required Guid TransactionId { get; init; }
    public required string Entity { get; init; }
    public string? RemoteId { get; set; }
    public string? PayloadHash { get; init; }
}
