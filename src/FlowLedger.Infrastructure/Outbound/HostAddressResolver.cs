using System.Net;

namespace FlowLedger.Infrastructure.Outbound;

/// <summary>
/// The name lookup the pinned-socket connect guard uses (<see cref="HomeAssistantWebhookSender.CreateHandler(IHostAddressResolver)"/>). A seam so tests can
/// make an approved name resolve to a private address at request time (DNS rebinding) without a real DNS server.
/// </summary>
internal interface IHostAddressResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

internal sealed class DnsHostAddressResolver : IHostAddressResolver
{
    public static readonly DnsHostAddressResolver Instance = new();

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}
