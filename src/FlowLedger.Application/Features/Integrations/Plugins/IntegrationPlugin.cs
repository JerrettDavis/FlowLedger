namespace FlowLedger.Application.Features.Integrations.Plugins;

internal enum PluginAuthKind
{
    ApiToken,
    OAuth2
}

[Flags]
internal enum PluginCapabilities
{
    None = 0,
    ImportTransactions = 1,
    ExportTransactions = 2,
    Reconcile = 4,
    MirrorDocuments = 8,
    InboundWebhooks = 16,
    ScheduledPull = 32
}

internal sealed record PluginDescriptor(
    string Id,
    string DisplayName,
    PluginAuthKind Auth,
    PluginCapabilities Capabilities,
    string ProviderPrefix,
    string SecretPurpose,
    IReadOnlyList<string> OfficialHosts,
    bool RequiresHostAllowlist);

internal interface IIntegrationPlugin
{
    PluginDescriptor Descriptor { get; }
}

/// <summary>
/// The per-request, per-tenant side of a plugin. Registered scoped as a keyed service (key = <see cref="PluginDescriptor.Id"/>), never
/// as a singleton: it may hold scoped services such as the tenant context. The descriptor stays on the singleton <see cref="IIntegrationPlugin"/>.
/// </summary>
internal interface IPluginConnection
{
    Task<PluginStatus> StatusAsync(CancellationToken ct);
    Task ConfigureAsync(PluginSetup setup, CancellationToken ct);
    Task<PluginTestResult> TestAsync(CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);

    /// <summary>The plugin's outbound kill switch (for example <c>InvoiceNinja:CallsPaused</c>): while on, nothing is sent for it, the host probe included.</summary>
    bool CallsPaused => false;
}

/// <summary>State is one of Disabled|NotConnected|Connected|NeedsAttention|HostPending.</summary>
internal sealed record PluginStatus(
    string PluginId,
    bool Enabled,
    bool Connected,
    string? Company,
    string? Host,
    string State,
    string? Message)
{
    /// <summary>
    /// The acting login may connect a local-network server without an approval (the gate's household-owner exception: household tenant, Owner
    /// role, not <c>SAAS_MODE</c>). Only tells the card which form to show; the gate still decides every save and request.
    /// </summary>
    public bool LocalNetworkAllowed { get; init; }
}

internal sealed record PluginSetup(string BaseUrl, string Token);

internal sealed record PluginTestResult(bool Ok, string? Company, string? Error);
