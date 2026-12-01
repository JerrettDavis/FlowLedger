namespace FlowLedger.Web.ApiClient;

public sealed record TaxLineDto(string Label, decimal Amount, string? Note);

public sealed record QuarterlyPaymentDto(DateOnly DueDate, decimal Amount, bool Past);

public sealed record TaxEstimateDto(
    int Year, string FilingStatus, decimal GrossIncome, decimal AdjustedGrossIncome, decimal Deduction, bool Itemizing,
    decimal TaxableIncome, decimal MarginalRate, decimal IncomeTax, decimal SelfEmploymentTax, decimal AdditionalMedicareTax,
    decimal NetInvestmentIncomeTax, decimal ChildTaxCredit, decimal FicaWithheld, decimal StateTax, decimal TotalTax, decimal EffectiveRate,
    decimal FederalLiability, decimal FederalPaidToDate, decimal FederalRemaining, decimal SafeHarborRequired,
    decimal EstimatedPaymentRemaining, List<QuarterlyPaymentDto> Quarterly, List<TaxLineDto> Lines, List<string> Assumptions, string Disclaimer);

public sealed record LedgerTaxFactsDto(
    int Year, DateOnly AsOf, decimal IncomeToDate, decimal ProjectedIncome, decimal FederalTaxPaid, decimal StateTaxPaid, int TransactionsRead);

public sealed record TaxInputsDto(decimal Wages, decimal SelfEmploymentNetIncome, decimal FederalPaidToDate);

public sealed record TaxEstimateResponseDto(
    TaxEstimateDto Estimate, LedgerTaxFactsDto Ledger, TaxInputsDto Inputs, bool IncomeFromLedger, List<string>? Warnings = null, List<int>? SupportedYears = null);

/// <summary>Null amounts mean "use the ledger" (income, payments) or "none".</summary>
public sealed record TaxRequestDto(
    int? Year, string FilingStatus, decimal? Wages, decimal? PreTaxRetirement, decimal? SelfEmploymentNetIncome, decimal? OtherOrdinaryIncome,
    decimal? LongTermCapitalGains, decimal? ItemizedDeductions, int? QualifyingChildren, decimal? StateRatePercent, decimal? FederalPaidToDate,
    decimal? PriorYearTotalTax);
