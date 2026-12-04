using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FlowLedger.Application.Features.Setup;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// One read-only SimpleFIN Bridge call: <c>GET {access-url}/accounts?balances-only=1</c>. The credentials in the access URL travel only in the Basic
/// Authorization header (never in the request URL), redirects are not followed, and no message or exception text repeats the URL. Used only when the
/// operator presses Verify.
/// </summary>
internal sealed class SimpleFinProbe(HttpClient http) : ISimpleFinProbe
{
    public async Task ProbeAsync(string accessUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(accessUrl, UriKind.Absolute, out var uri))
        {
            throw new SetupProbeException("The access URL is not a valid URL.");
        }

        var credentials = Uri.UnescapeDataString(uri.UserInfo);
        var clean = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri;
        var target = new Uri(clean.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/accounts?balances-only=1", UriKind.Absolute);

        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new SetupProbeException("SimpleFIN Bridge rejected the access URL (revoked, expired or mistyped). Claim a new setup token and use the new access URL.");
                case HttpStatusCode.PaymentRequired:
                    throw new SetupProbeException("SimpleFIN Bridge answered 402: the Bridge subscription needs attention. Check your SimpleFIN Bridge account.");
                case HttpStatusCode.TooManyRequests:
                    throw new SetupProbeException("SimpleFIN Bridge is rate limiting this access URL (it allows a small number of requests a day). Try again tomorrow.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SetupProbeException($"SimpleFIN Bridge answered HTTP {(int)response.StatusCode}. Try again shortly.");
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !ct.IsCancellationRequested)
        {
            // The inner exception names at most the host (HttpClient never puts the Authorization header or user info in its message).
            throw new SetupProbeException("Could not reach SimpleFIN Bridge from this server (network, DNS or timeout). Check outbound access and the host in the access URL.", ex);
        }
    }
}

/// <summary>One read-only MX call: <c>GET /users?records_per_page=1</c> with Basic auth (client id and API key). Nothing is created; the key never leaves the header.</summary>
internal sealed class MxProbe(HttpClient http) : IMxProbe
{
    internal const string SandboxBaseUrl = "https://int-api.mx.com";
    internal const string ProductionBaseUrl = "https://api.mx.com";
    private const string MediaType = "application/vnd.mx.api.v1+json";

    public async Task ProbeAsync(string environment, string clientId, string apiKey, CancellationToken ct)
    {
        var baseUrl = string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase) ? ProductionBaseUrl : SandboxBaseUrl;
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/users?records_per_page=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{apiKey}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaType));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new SetupProbeException($"MX rejected the client id and API key for {environment}. Check they are {environment} credentials and the environment above matches.");
                case HttpStatusCode.Forbidden:
                    throw new SetupProbeException("MX accepted the credentials but this client may not list users. Check the client's permissions in the MX dashboard.");
                case HttpStatusCode.TooManyRequests:
                    throw new SetupProbeException("MX is rate limiting this client. Try again shortly.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SetupProbeException($"MX answered HTTP {(int)response.StatusCode}. Try again shortly.");
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !ct.IsCancellationRequested)
        {
            throw new SetupProbeException($"Could not reach MX from this server (network, DNS or timeout). Check outbound access to {new Uri(baseUrl).Host}.", ex);
        }
    }
}
