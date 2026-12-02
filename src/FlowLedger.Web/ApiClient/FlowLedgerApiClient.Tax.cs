namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    public Task<TaxProfileDto?> GetTaxProfileAsync(CancellationToken ct = default) =>
        StrategyCallAsync<TaxProfileDto>("load your tax profile", HttpMethod.Get, "/api/tax/profile", null, ct);

    public async Task<TaxProfileDto?> SaveTaxProfileAsync(TaxProfileDto profile, CancellationToken ct = default) =>
        await ExecuteAsync("save your tax profile", async () =>
        {
            var response = await _http.PutAsJsonAsync("/api/tax/profile", profile, ct);
            await ThrowIfFailedAsync(response, "save the tax profile", ct);
            return await response.Content.ReadFromJsonAsync<TaxProfileDto>(JsonOptions, ct);
        });

    public Task<TaxEstimateResponseDto?> EstimateTaxAsync(TaxRequestDto request, CancellationToken ct = default) =>
        StrategyCallAsync<TaxEstimateResponseDto>("estimate your taxes", HttpMethod.Post, "/api/tax/estimate", request, ct);

    public Task<PayStubProjectionDto?> ProjectPayStubAsync(PayStubRequestDto request, CancellationToken ct = default) =>
        StrategyCallAsync<PayStubProjectionDto>("project your pay stub", HttpMethod.Post, "/api/tax/paystub-projection", request, ct);
}
