using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FlowLedger.Application.Features.Setup;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// The Stripe calls that create things for the wizard's provisioning action (#338). Form-encoded, the key only in the Authorization header, never a URL
/// or a log line. Lookups use handles FlowLedger owns (price lookup key, product and portal metadata, webhook URL) so a repeat finds what the last run made.
/// Every failure becomes a <see cref="SetupProbeException"/> whose message names what to fix and never the key or a response body.
/// </summary>
internal sealed class StripeProvisioningClient(HttpClient http) : IStripeProvisioningClient
{
    internal const string CatalogueMetadata = "flowledger_catalogue_id";
    internal const string PortalMetadata = "flowledger_managed";

    public async Task<StripeProductRef?> FindProductAsync(string secretKey, string catalogueId, CancellationToken ct)
    {
        await foreach (var product in ListAsync(secretKey, "v1/products", "active=true", ct))
        {
            if (product.TryGetProperty("metadata", out var meta) && meta.TryGetProperty(CatalogueMetadata, out var id) && id.GetString() == catalogueId)
            {
                return new StripeProductRef(Str(product, "id"), Str(product, "name"));
            }
        }

        return null;
    }

    public async Task<StripeProductRef> CreateProductAsync(string secretKey, string catalogueId, string name, CancellationToken ct)
    {
        using var doc = await PostAsync(secretKey, "v1/products", Form(("name", name), ($"metadata[{CatalogueMetadata}]", catalogueId), ("metadata[managed_by]", "flowledger")), ct);
        return new StripeProductRef(Str(doc.RootElement, "id"), name);
    }

    public async Task<StripePriceRef?> FindPriceAsync(string secretKey, string lookupKey, CancellationToken ct)
    {
        using var doc = await GetAsync(secretKey, "v1/prices?limit=1&lookup_keys[]=" + Uri.EscapeDataString(lookupKey), ct);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
        {
            return null;
        }

        return ToPrice(data[0]);
    }

    public async Task<StripePriceRef> CreatePriceAsync(
        string secretKey, string productId, string lookupKey, string catalogueId, long unitAmount, string currency, bool transferLookupKey, CancellationToken ct)
    {
        var fields = new List<(string, string)>
        {
            ("product", productId),
            ("currency", currency),
            ("unit_amount", unitAmount.ToString(CultureInfo.InvariantCulture)),
            ("recurring[interval]", "month"),
            ("lookup_key", lookupKey),
            ($"metadata[{CatalogueMetadata}]", catalogueId),
        };
        if (transferLookupKey)
        {
            fields.Add(("transfer_lookup_key", "true"));
        }

        using var doc = await PostAsync(secretKey, "v1/prices", Form([.. fields]), ct);
        return ToPrice(doc.RootElement);
    }

    public async Task<StripeWebhookRef?> FindWebhookAsync(string secretKey, string url, CancellationToken ct)
    {
        await foreach (var hook in ListAsync(secretKey, "v1/webhook_endpoints", null, ct))
        {
            if (string.Equals(Str(hook, "url"), url, StringComparison.Ordinal))
            {
                var events = hook.TryGetProperty("enabled_events", out var list) && list.ValueKind == JsonValueKind.Array
                    ? [.. list.EnumerateArray().Select(e => e.GetString() ?? string.Empty)]
                    : (IReadOnlyList<string>)[];
                return new StripeWebhookRef(Str(hook, "id"), url, events, Str(hook, "status"));
            }
        }

        return null;
    }

    public async Task<StripeWebhookCreated> CreateWebhookAsync(string secretKey, string url, IReadOnlyList<string> events, CancellationToken ct)
    {
        var fields = new List<(string, string)> { ("url", url), ("description", "FlowLedger billing (created by the setup wizard)") };
        fields.AddRange(events.Select(e => ("enabled_events[]", e)));
        using var doc = await PostAsync(secretKey, "v1/webhook_endpoints", Form([.. fields]), ct);
        var secret = Str(doc.RootElement, "secret");
        if (secret.Length == 0)
        {
            throw new SetupProbeException("Stripe created the webhook endpoint but did not return its signing secret. Delete the endpoint in the Stripe dashboard and run provisioning again.");
        }

        return new StripeWebhookCreated(Str(doc.RootElement, "id"), secret);
    }

    public async Task SetWebhookEventsAsync(string secretKey, string webhookId, IReadOnlyList<string> events, CancellationToken ct)
    {
        using var doc = await PostAsync(secretKey, "v1/webhook_endpoints/" + Uri.EscapeDataString(webhookId), Form([.. events.Select(e => ("enabled_events[]", e))]), ct);
    }

    public async Task DeleteWebhookAsync(string secretKey, string webhookId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "v1/webhook_endpoints/" + Uri.EscapeDataString(webhookId));
        using var doc = await SendAsync(secretKey, request, ct);
    }

    public async Task<StripePortalRef?> FindPortalAsync(string secretKey, CancellationToken ct)
    {
        await foreach (var cfg in ListAsync(secretKey, "v1/billing_portal/configurations", null, ct))
        {
            if (cfg.TryGetProperty("metadata", out var meta) && meta.TryGetProperty(PortalMetadata, out var flag) && flag.GetString() == "true")
            {
                return new StripePortalRef(Str(cfg, "id"), cfg.TryGetProperty("default_return_url", out var url) ? url.GetString() : null);
            }
        }

        return null;
    }

    public async Task<StripePortalRef> UpsertPortalAsync(string secretKey, string? existingId, string returnUrl, CancellationToken ct)
    {
        var fields = new List<(string, string)>
        {
            ("default_return_url", returnUrl),
            ("business_profile[headline]", "Manage your FlowLedger subscription"),
            ("features[invoice_history][enabled]", "true"),
            ("features[payment_method_update][enabled]", "true"),
            ("features[customer_update][enabled]", "true"),
            ("features[customer_update][allowed_updates][]", "email"),
            ("features[customer_update][allowed_updates][]", "address"),
            ("features[customer_update][allowed_updates][]", "name"),
            ("features[subscription_cancel][enabled]", "true"),
            ("features[subscription_cancel][mode]", "at_period_end"),
            ($"metadata[{PortalMetadata}]", "true"),
        };
        var path = existingId is null ? "v1/billing_portal/configurations" : "v1/billing_portal/configurations/" + Uri.EscapeDataString(existingId);
        using var doc = await PostAsync(secretKey, path, Form([.. fields]), ct);
        return new StripePortalRef(Str(doc.RootElement, "id"), returnUrl);
    }

    private static StripePriceRef ToPrice(JsonElement price) => new(
        Str(price, "id"),
        price.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.String ? product.GetString()! : string.Empty,
        price.TryGetProperty("unit_amount", out var amount) && amount.ValueKind == JsonValueKind.Number ? amount.GetInt64() : null,
        Str(price, "currency"),
        price.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True,
        price.TryGetProperty("type", out var type) && type.GetString() == "recurring",
        price.TryGetProperty("recurring", out var recurring) && recurring.ValueKind == JsonValueKind.Object && recurring.TryGetProperty("interval", out var interval) ? interval.GetString() : null);

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private async IAsyncEnumerable<JsonElement> ListAsync(string secretKey, string path, string? query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? after = null;
        for (var page = 0; page < 20; page++)
        {
            var url = $"{path}?limit=100" + (query is null ? string.Empty : "&" + query) + (after is null ? string.Empty : "&starting_after=" + Uri.EscapeDataString(after));
            using var doc = await GetAsync(secretKey, url, ct);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }

            string? last = null;
            foreach (var item in data.EnumerateArray())
            {
                last = Str(item, "id");
                yield return item.Clone();
            }

            if (last is null || !(root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True))
            {
                yield break;
            }

            after = last;
        }
    }

    private async Task<JsonDocument> GetAsync(string secretKey, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync(secretKey, request, ct);
    }

    private async Task<JsonDocument> PostAsync(string secretKey, string url, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        return await SendAsync(secretKey, request, ct);
    }

    private async Task<JsonDocument> SendAsync(string secretKey, HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new SetupProbeException("Could not reach Stripe from this server (network, DNS or timeout). Check outbound access to api.stripe.com.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new SetupProbeException(Describe(response.StatusCode, request.RequestUri?.AbsolutePath ?? string.Empty));
            }

            try
            {
                return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            }
            catch (JsonException ex)
            {
                throw new SetupProbeException("Stripe answered with something that is not JSON. Try again shortly.", ex);
            }
        }
    }

    private static string Describe(HttpStatusCode status, string path) => status switch
    {
        HttpStatusCode.Unauthorized => "Stripe rejected the key (invalid, expired or revoked).",
        HttpStatusCode.Forbidden => $"The Stripe key may not use {path}. A restricted key needs write access to Products, Prices, Webhook Endpoints and Customer portal configuration; or use the standard secret key for this one step.",
        HttpStatusCode.TooManyRequests => "Stripe is rate limiting this key. Try again shortly.",
        HttpStatusCode.BadRequest => $"Stripe refused the request to {path} (HTTP 400). Check the catalogue values (prices, currency) and the public address.",
        _ => $"Stripe answered HTTP {(int)status} for {path}. Try again shortly.",
    };
}
