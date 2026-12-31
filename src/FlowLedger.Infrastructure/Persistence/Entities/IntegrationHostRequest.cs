namespace FlowLedger.Infrastructure.Persistence.Entities;

/// <summary>
/// The tenant side of the host allowlist: this tenant asked for <see cref="Host"/> to be approved for <see cref="PluginId"/>. The decision
/// itself is global and lives in the directory (<c>directory.integration_hosts</c>), so no status is copied here. One row per tenant, plugin and host.
/// </summary>
internal sealed class IntegrationHostRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid TenantId { get; init; }
    public required string PluginId { get; init; }

    /// <summary>The normalised origin (<c>https://host[:port]</c>), never the path or query the user typed.</summary>
    public required string Host { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
}
