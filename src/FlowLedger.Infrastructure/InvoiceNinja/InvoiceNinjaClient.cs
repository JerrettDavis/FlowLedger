using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Integrations.Abstractions;

namespace FlowLedger.Infrastructure.InvoiceNinja;

/// <summary>What an authenticated <c>/api/v1/ping</c> answered.</summary>
internal sealed record InvoiceNinjaPing(string Company, string? User);

/// <summary>
/// The Invoice Ninja v5 API (docs/integrations/invoice-ninja-api-notes.md). Every call goes through <see cref="PluginHttp"/>, which re-runs the host
/// gate first and sends only to the origin it approved, so this class never holds a raw client. Failures map to one vocabulary:
/// 401 and 403 (the server really answers a bad token with 403 "Invalid token") are a <c>token</c> validation error; 429 is
/// <see cref="RateLimitedProviderException"/>; 5xx, timeouts and transport failures (including an answer over the 256 KB cap) are
/// <see cref="TransientProviderException"/> with ADR 0018's <see cref="ProviderIssueKind.ProviderUnavailable"/>; anything else that is not the
/// ping shape is a <c>baseUrl</c> error. A refused host surfaces as <see cref="PluginHostBlockedException"/> (nothing was sent). Messages are fixed
/// text: the token, response bodies and transport detail never appear in them, and no inner exception is attached.
/// </summary>
internal sealed class InvoiceNinjaClient(PluginHttp http, TimeProvider clock)
{
    public const string TokenRejected = "Invoice Ninja rejected this token.";
    public const string NotInvoiceNinja = "This server did not answer like Invoice Ninja. Check the address (the server root, without /api).";
    public const string Unavailable = "Invoice Ninja is not answering right now. Try again later.";

    public async Task<InvoiceNinjaPing> PingAsync(string baseUrl, string token, bool isHouseholdOwner, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/ping", UriKind.Relative));
        request.Headers.TryAddWithoutValidation("X-API-TOKEN", token);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(baseUrl, isHouseholdOwner, request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("company_name", out var company) && company.ValueKind == JsonValueKind.String)
            {
                var user = json.RootElement.TryGetProperty("user_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                return new InvoiceNinjaPing(company.GetString()!, user);
            }
        }
        catch (JsonException)
        {
            // Not JSON, so not the ping answer: reported below.
        }

        throw new PluginValidationException("baseUrl", NotInvoiceNinja);
    }

    /// <summary>Sends through the gate and returns only a 2xx answer; every other outcome becomes the vocabulary above.</summary>
    private async Task<HttpResponseMessage> SendAsync(string baseUrl, bool isHouseholdOwner, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(InvoiceNinjaPlugin.Definition, baseUrl, isHouseholdOwner, request, ct);
        }
        catch (HttpRequestException)
        {
            throw Down();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Down();
        }

        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            return response;
        }

        using (response)
        {
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new PluginValidationException("token", TokenRejected),
                HttpStatusCode.TooManyRequests => new RateLimitedProviderException("Invoice Ninja is limiting requests. Try again shortly.", RetryAfter(response)),
                _ when status >= 500 => Down(),
                _ => new PluginValidationException("baseUrl", NotInvoiceNinja),
            };
        }
    }

    private static TransientProviderException Down() => new(Unavailable) { Kind = ProviderIssueKind.ProviderUnavailable };

    private DateTimeOffset RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Date: { } date } => date,
        { Delta: { } delta } => clock.GetUtcNow() + delta,
        _ => clock.GetUtcNow().AddMinutes(1),
    };
}
