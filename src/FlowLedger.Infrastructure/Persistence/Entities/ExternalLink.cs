namespace FlowLedger.Infrastructure.Persistence.Entities;

/// <summary>
/// Many-to-many link between a record in a plugin's remote system and a FlowLedger row. One payment can link several
/// invoices and one deposit several payments, so the remote side is not unique on its own.
/// </summary>
internal sealed class ExternalLink
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid TenantId { get; init; }
    public required string PluginId { get; init; }
    public required string Scope { get; init; }
    public required string RemoteKind { get; init; }
    public required string RemoteId { get; init; }
    public required string LocalKind { get; init; }
    public required Guid LocalId { get; init; }
    public string? PayloadHash { get; init; }
    public DateTimeOffset LinkedAt { get; init; } = DateTimeOffset.UtcNow;
}
