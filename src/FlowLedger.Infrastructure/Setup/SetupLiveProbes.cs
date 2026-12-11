using System.Text;
using System.Text.Json;
using FlowLedger.Application.Features.Setup;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// One anonymous GET of a provider's public OIDC discovery document (Google, Microsoft, Apple). No credential and no user login is involved, redirects are
/// not followed, https only, and the body is size-capped. Used only when the operator presses Verify or Live check.
/// </summary>
internal sealed class OidcDiscoveryProbe(HttpClient http) : IOidcDiscoveryProbe
{
    private const int MaxBytes = 256 * 1024;

    public async Task<OidcMetadata> FetchAsync(string discoveryUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(discoveryUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new SetupProbeException("The provider's discovery address is not an https URL.");
        }

        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new SetupProbeException($"The provider's discovery document answered HTTP {(int)response.StatusCode} from {uri.Host}. Try again shortly.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBytes)
                {
                    throw new SetupProbeException($"The discovery document from {uri.Host} is unexpectedly large; ignoring it.");
                }
            }

            buffer.Position = 0;
            using var doc = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
            var root = doc.RootElement;
            string? Str(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return Str("issuer") is { Length: > 0 } issuer
                ? new OidcMetadata(issuer, Str("authorization_endpoint"), Str("token_endpoint"))
                : throw new SetupProbeException($"The discovery document from {uri.Host} has no issuer.");
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !ct.IsCancellationRequested)
        {
            throw new SetupProbeException($"Could not reach {uri.Host} from this server (network, DNS or timeout). Check outbound access.", ex);
        }
        catch (JsonException ex)
        {
            throw new SetupProbeException($"The discovery document from {uri.Host} is not valid JSON.", ex);
        }
    }
}

/// <summary>
/// Reachability of the Quiltt API: one anonymous GraphQL request with no Authorization header. Any answer below 500 (Quiltt answers 401 to an anonymous
/// call) proves DNS, TLS and routing work from this server. The server key is never sent: the only call that takes it creates a profile.
/// </summary>
internal sealed class QuilttProbe(HttpClient http) : IQuilttProbe
{
    internal const string DefaultApiBaseUrl = "https://api.quiltt.io/v1/";

    public async Task ProbeAsync(CancellationToken ct)
    {
        var baseUri = new Uri(DefaultApiBaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "graphql"))
        {
            Content = new StringContent("{\"query\":\"{ __typename }\"}", Encoding.UTF8, "application/json"),
        };
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode >= 500)
            {
                throw new SetupProbeException($"Quiltt answered HTTP {(int)response.StatusCode}. Check status.quiltt.io and try again shortly.");
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !ct.IsCancellationRequested)
        {
            throw new SetupProbeException($"Could not reach Quiltt from this server (network, DNS or timeout). Check outbound access to {baseUri.Host}.", ex);
        }
    }
}
