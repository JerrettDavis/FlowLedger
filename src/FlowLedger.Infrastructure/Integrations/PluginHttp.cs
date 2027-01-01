using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Outbound;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>The host gate refused the request; nothing was sent.</summary>
internal sealed class PluginHostBlockedException(string message) : InvalidOperationException(message);

internal static class PluginHttpClients
{
    public const int MaxResponseBytes = 256 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Marks a request that <see cref="PluginHttp"/> checked: the origin the gate approved for it.</summary>
    internal static readonly HttpRequestOptionsKey<string> CheckedOriginKey = new("flowledger-plugin-checked-origin");

    public static string Name(string pluginId, bool local) => local ? $"plugin:{pluginId}:local" : $"plugin:{pluginId}";

    /// <summary><c>scheme://host[:port]</c> with the IDNA host, the same shape the gate returns.</summary>
    internal static string Origin(Uri uri)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        return uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port}";
    }
}

internal sealed record PluginHttpClientRegistration(string PluginId);

/// <summary>Which plugins have guarded clients. An unregistered name would get the framework's default handler (no connect guard), so it is refused.</summary>
internal sealed class PluginHttpClientNames(IEnumerable<PluginHttpClientRegistration> registrations)
{
    public bool Has(string pluginId) => registrations.Any(r => string.Equals(r.PluginId, pluginId, StringComparison.Ordinal));
}

/// <summary>
/// On every plugin client, ahead of the pinned socket (a plugin may add handlers after it, such as the connector call guard, which only ever refuse
/// or record): a request that did not come through <see cref="PluginHttp"/> (no checked origin,
/// or a different origin than the gate approved) is refused, so a plugin cannot reach a host by using its named client directly.
/// </summary>
internal sealed class GateCheckedHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri
            || !request.Options.TryGetValue(PluginHttpClients.CheckedOriginKey, out var origin)
            || !string.Equals(PluginHttpClients.Origin(uri), origin, StringComparison.Ordinal))
        {
            throw new PluginHostBlockedException("Plugin requests must go through the host gate.");
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// The checked transport for plugin calls (Task 8's clients send through it). Before EVERY request it re-runs <see cref="IntegrationHostGate"/>, so a
/// host revoked after the connection was saved is refused without any HTTP call; it then sends to exactly the origin the gate normalised (never a
/// re-parse of the stored text), on the plugin's own pinned-socket client, which re-resolves the name and refuses a private answer at connect time
/// (DNS rebinding). The caller passes a request with a path-and-query relative URI; anything that would leave the approved origin is refused.
/// Responses are buffered with the 256 KB cap (a larger one throws <see cref="HttpRequestException"/>).
/// </summary>
internal sealed class PluginHttp(IHttpClientFactory http, IntegrationHostGate gate, PluginHttpClientNames names)
{
    public async Task<HttpResponseMessage> SendAsync(PluginDescriptor plugin, string baseUrl, bool isHouseholdOwner, HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { } relative || relative.IsAbsoluteUri || !relative.OriginalString.StartsWith('/') || relative.OriginalString.StartsWith("//", StringComparison.Ordinal)
            || relative.OriginalString.Contains('\\'))
        {
            throw new ArgumentException("A plugin request must carry a path relative to the approved server (starting with a single '/').", nameof(request));
        }

        if (!names.Has(plugin.Id))
        {
            throw new InvalidOperationException($"Plugin '{plugin.Id}' has no guarded HTTP client registered.");
        }

        var check = await gate.CheckAsync(plugin, baseUrl, isHouseholdOwner, ct);
        if (!check.Allowed || check.Normalized is null)
        {
            throw new PluginHostBlockedException(check.Reason ?? "This host is not allowed.");
        }

        var target = new Uri(new Uri(check.Normalized), relative.OriginalString);
        if (!string.Equals(PluginHttpClients.Origin(target), check.Normalized, StringComparison.Ordinal))
        {
            throw new ArgumentException("A plugin request must stay on the approved server.", nameof(request));
        }

        request.RequestUri = target;
        request.Options.Set(PluginHttpClients.CheckedOriginKey, check.Normalized);
        request.Options.Set(HomeAssistantWebhookSender.AllowLocalKey, check.LocalNetwork);
        var client = http.CreateClient(PluginHttpClients.Name(plugin.Id, check.LocalNetwork));
        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }
}
