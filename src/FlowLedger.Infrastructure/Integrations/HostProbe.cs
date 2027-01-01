using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using FlowLedger.Application.Features.HomeAssistant;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Infrastructure.Outbound;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>
/// Automated validation of a submitted plugin host. In order: the host must normalise (<see cref="IntegrationHost"/>); every address it resolves to
/// must be public (checked here, before anything is sent; the connect guard re-checks the address it actually dials); then one unauthenticated
/// request through the pinned-socket client, which never follows a redirect. A redirect answer counts as reachable but never as the fingerprint.
/// No token is sent, nothing from the response is stored except the pass/fail flags and a fixed short detail.
/// </summary>
internal sealed class HostProbe(IHttpClientFactory http, IHostAddressResolver resolver) : IHostProbe
{
    public const string HttpClientName = "plugin-host-probe";
    public const int MaxResponseBytes = 64 * 1024;

    private sealed record Fingerprint(string Path, Func<HttpResponseMessage, string, bool> Matches);

    /// <summary>Per plugin: where to knock and what only that server answers. Invoice Ninja: docs/integrations/invoice-ninja-api-notes.md.</summary>
    private static readonly Dictionary<string, Fingerprint> Fingerprints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["invoice-ninja"] = new("/api/v1/ping", InvoiceNinja),
    };

    public async Task<HostProbeResult> ProbeAsync(string pluginId, string host, CancellationToken ct)
    {
        if (!IntegrationHost.TryNormalize(host, allowNonDefaultPorts: true, out var origin, out var error))
        {
            return new HostProbeResult(false, false, false, false, error);
        }

        var name = new Uri(origin!).IdnHost;
        IPAddress[] addresses;
        try
        {
            addresses = await resolver.ResolveAsync(name, ct);
        }
        catch (SocketException)
        {
            return new HostProbeResult(false, false, false, false, "The server name does not resolve.");
        }

        if (addresses.Length == 0 || addresses.Any(a => HomeAssistantWebhookUrl.Classify(a) != HomeAssistantWebhookUrl.NetworkKind.Public))
        {
            return new HostProbeResult(false, false, false, false, "The server name resolves to a private, local or reserved address.");
        }

        var fingerprint = Fingerprints.GetValueOrDefault(pluginId);
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + (fingerprint?.Path ?? "/"));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Options.Set(HomeAssistantWebhookSender.AllowLocalKey, false);
        try
        {
            using var client = http.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                return new HostProbeResult(true, true, true, false, $"The server answered with a redirect (HTTP {status}); redirects are not followed.");
            }

            if (fingerprint is null)
            {
                return new HostProbeResult(true, true, true, false, "No automatic server check exists for this plugin.");
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return fingerprint.Matches(response, body)
                ? new HostProbeResult(true, true, true, true, "The server answered like this plugin's server.")
                : new HostProbeResult(true, true, true, false, $"The server answered (HTTP {status}), but not like this plugin's server.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return new HostProbeResult(false, false, true, false, "The server's TLS certificate is not valid for this name.");
        }
        catch (HttpRequestException)
        {
            return new HostProbeResult(false, false, true, false, "Could not reach the server.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HostProbeResult(false, false, true, false, "The server did not answer in time.");
        }
    }

    /// <summary>
    /// The unauthenticated ping refusal: 403 (401 tolerated, as the docs claim), a JSON object whose <c>message</c> is exactly <c>Invalid token</c>,
    /// and at least one of Invoice Ninja's version headers.
    /// </summary>
    private static bool InvoiceNinja(HttpResponseMessage response, string body)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            || !(response.Headers.Contains("X-APP-VERSION") || response.Headers.Contains("X-MINIMUM-CLIENT-VERSION")))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && message.GetString() == "Invalid token";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
