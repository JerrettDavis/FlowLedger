using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Application.Features.Integrations.Hosts;

/// <summary>
/// The automated checks run when a tenant submits a host for validation. No user token is ever sent: the probe makes one unauthenticated request
/// through the pinned-socket transport, never follows a redirect and never reaches a private address.
/// </summary>
internal interface IHostProbe
{
    Task<HostProbeResult> ProbeAsync(string pluginId, string host, CancellationToken ct);
}

/// <summary>
/// Thrown by a probe that stopped before it sent anything to the server (so no outbound call was made). It is the one failure that gives the
/// host's probe claim back at once; any other failure may have reached the server and starts the cooldown like a result would.
/// </summary>
internal sealed class HostProbeNotSentException(string message) : Exception(message);

/// <param name="Reachable">The server answered over https.</param>
/// <param name="TlsValid">The certificate chain validated for the host name.</param>
/// <param name="PublicAddressesOnly">Every address the name resolves to is public.</param>
/// <param name="Fingerprint">The answer has the plugin's server shape (for Invoice Ninja: the unauthenticated ping refusal).</param>
/// <param name="Detail">A short operator-facing summary; never a response body or header value.</param>
internal sealed record HostProbeResult(bool Reachable, bool TlsValid, bool PublicAddressesOnly, bool Fingerprint, string? Detail)
{
    public bool AllPassed => Reachable && TlsValid && PublicAddressesOnly && Fingerprint;
}

/// <summary>
/// Puts every stored connection of a plugin whose host lost its approval into the ADR 0018 "needs attention" state (issue kind
/// <c>Disconnected</c>, user action required), across every tenant. Secrets, links and data are kept; the connection-attention alert follows
/// from the persisted issue.
/// </summary>
internal interface IPluginHostRevocation
{
    /// <returns>The number of connection rows marked.</returns>
    Task<int> MarkRevokedAsync(PluginDescriptor plugin, string normalizedHost, CancellationToken ct);
}
