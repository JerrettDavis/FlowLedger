namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    /// <summary>The account's subscription; null when the API has billing off (404), so the UI can stay hidden.</summary>
    public Task<SubscriptionStatusDto?> GetSubscriptionStatusAsync(CancellationToken ct = default) =>
        GetJsonAsync<SubscriptionStatusDto>("/api/billing/status", "load your subscription", nullOn404: true, ct);

    /// <summary>The operator margin report; null when the API has billing off (404) or the caller is not the household operator (403).</summary>
    public async Task<BillingMarginReportDto?> GetBillingMarginAsync(CancellationToken ct = default) =>
        await ExecuteAsync("load the margin report", async () =>
        {
            using var response = await _http.GetAsync("/api/billing/margin", ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<BillingMarginReportDto>(JsonOptions, ct) : null;
        });

    /// <summary>Starts a hosted Checkout for the base plan, the chosen add-ons and connectivity; returns the address to send the browser to.</summary>
    public Task<string?> StartCheckoutAsync(IReadOnlyList<string> addOns, bool includeConnectivity, CancellationToken ct = default) =>
        RedirectAsync("/api/billing/checkout", "start checkout", new BillingCheckoutRequestDto(addOns, includeConnectivity), ct);

    /// <summary>Opens the hosted billing portal; returns the address to send the browser to.</summary>
    public Task<string?> OpenBillingPortalAsync(CancellationToken ct = default) =>
        RedirectAsync("/api/billing/portal", "open the billing portal", null, ct);

    private async Task<string?> RedirectAsync(string path, string description, object? body, CancellationToken ct) =>
        await ExecuteAsync(description, async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            using var response = await _http.SendAsync(request, ct);
            await ThrowIfFailedAsync(response, description, ct);
            return (await response.Content.ReadFromJsonAsync<BillingRedirectDto>(JsonOptions, ct))?.Url;
        });
}
