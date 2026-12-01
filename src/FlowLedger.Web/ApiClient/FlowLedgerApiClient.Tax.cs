namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    public Task<TaxEstimateResponseDto?> EstimateTaxAsync(TaxRequestDto request, CancellationToken ct = default) =>
        StrategyCallAsync<TaxEstimateResponseDto>("estimate your taxes", HttpMethod.Post, "/api/tax/estimate", request, ct);
}
