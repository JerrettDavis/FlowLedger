namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    public Task<List<int>?> GetTaxYearsAsync(CancellationToken ct = default) =>
        StrategyCallAsync<List<int>>("load tax years", HttpMethod.Get, "/api/tax/years", null, ct);

    public Task<TaxEstimateResponseDto?> EstimateTaxAsync(TaxRequestDto request, CancellationToken ct = default) =>
        StrategyCallAsync<TaxEstimateResponseDto>("estimate your taxes", HttpMethod.Post, "/api/tax/estimate", request, ct);
}
