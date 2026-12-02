using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Accounts;
using FlowLedger.Application.Features.Categories;
using FlowLedger.Application.Features.Insights;
using FlowLedger.Application.Features.Investments;
using FlowLedger.Application.Features.Transactions;
using FlowLedger.Domain.Aggregates;

namespace FlowLedger.Application.Features.Tax;

/// <summary>What the caller typed. Null means "derive it from the ledger" (income) or "none" (everything else).</summary>
internal sealed record TaxEstimateRequest(
    int? Year,
    FilingStatus? FilingStatus,
    decimal? Wages,
    decimal? PreTaxRetirement,
    decimal? SelfEmploymentNetIncome,
    decimal? OtherOrdinaryIncome,
    decimal? LongTermCapitalGains,
    decimal? ItemizedDeductions,
    int? QualifyingChildren,
    decimal? StateRatePercent,
    decimal? FederalPaidToDate,
    decimal? PriorYearTotalTax,
    int? Age65Count = null,
    decimal? BusinessExpenses = null);   // business costs not yet netted out of the self-employment profit (a planned or unrecorded expense)

/// <summary>Income and tax payments the ledger already shows for a year, plus a full-year projection of the income.</summary>
internal sealed record LedgerTaxFacts(
    int Year, DateOnly AsOf, decimal IncomeToDate, decimal ProjectedIncome, decimal FederalTaxPaid, decimal StateTaxPaid, int TransactionsRead);

internal sealed record TaxEstimateResponse(
    TaxEstimate Estimate, LedgerTaxFacts Ledger, TaxInputs Inputs, bool IncomeFromLedger, IReadOnlyList<string> Warnings, IReadOnlyList<int> SupportedYears,
    TaxProfile Profile, DeductionEstimate Deductions, bool ProfileSaved, IReadOnlyList<TaxSuggestion> Suggestions);

/// <summary>Reads the ledger for a tax year, fills in whatever the caller left blank, and runs <see cref="TaxEngine"/>.</summary>
internal sealed class TaxService(
    ITransactionRepository repo, IAccountRepository accounts, ICategoryRepository categories, TimeProvider time,
    ITaxProfileStore? profiles = null, FlowLedger.SharedKernel.ITenantContext? tenant = null)
{
    private const int TransferPadDays = 14;
    private const string FederalTaxPath = "Taxes/Federal Tax";
    private const string StateTaxPath = "Taxes/State Tax";

    public static IReadOnlyList<int> SupportedYears => TaxYearParameters.SupportedYears;

    public async Task<TaxEstimateResponse> EstimateAsync(TaxEstimateRequest r, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var year = r.Year ?? Math.Clamp(today.Year, TaxYearParameters.SupportedYears.Min(), TaxYearParameters.SupportedYears.Max());
        if (TaxYearParameters.For(year) is null)
        {
            throw new ArgumentOutOfRangeException(nameof(r), $"Tax year {year} is not supported.");
        }

        var saved = profiles is not null && tenant is not null ? await profiles.GetAsync(tenant.TenantId, ct) : null;
        var profile = saved ?? TaxProfile.Default;
        var (facts, deductions) = await LoadFactsAsync(year, today, ct);
        // Precedence for income: what was typed for this estimate, then the profile's expected annual figures, then ledger deposits.
        var wagesGiven = r.Wages ?? profile.ExpectedWages;
        var businessExpenses = Math.Max(0m, r.BusinessExpenses ?? 0m);
        var seBase = r.SelfEmploymentNetIncome ?? profile.ExpectedSelfEmploymentProfit;
        decimal? seGiven = seBase is null && businessExpenses == 0 ? null : (seBase ?? 0m) - businessExpenses;
        var hasIncomeInput = wagesGiven is not null || seBase is not null;
        var fromProfile = r.Wages is null && r.SelfEmploymentNetIncome is null && hasIncomeInput;
        var wages = wagesGiven ?? (hasIncomeInput ? 0m : facts.ProjectedIncome);
        var withholdingToDate = profile.ExpectedFederalWithholding is { } annualWithholding ? annualWithholding * YearFraction(year, today) : 0m;
        var inputs = new TaxInputs(
            year, r.FilingStatus ?? profile.FilingStatus, wages, r.PreTaxRetirement ?? profile.ExpectedPreTaxRetirement ?? 0m, seGiven ?? 0m, r.OtherOrdinaryIncome ?? profile.ExpectedOtherIncome ?? 0m,
            r.LongTermCapitalGains ?? 0m, r.ItemizedDeductions ?? 0m, r.QualifyingChildren ?? profile.QualifyingChildren, r.StateRatePercent ?? profile.StateRatePercent,
            r.FederalPaidToDate ?? (facts.FederalTaxPaid + Math.Round(withholdingToDate, 2)), r.PriorYearTotalTax ?? profile.PriorYearTotalTax, r.Age65Count ?? profile.Age65Count,
            deductions.Candidates, profile.DependentCareExpenses, profile.PriorYearAgi);

        var asOf = year == today.Year ? today : year < today.Year ? new DateOnly(year + 1, 12, 31) : new DateOnly(year, 1, 1);
        var estimate = TaxEngine.Estimate(inputs, asOf);
        if (fromProfile)
        {
            estimate = estimate with { Assumptions = [.. estimate.Assumptions, "Income, retirement deferrals and withholding come from your tax profile's expected annual figures."] };
        }

        if (businessExpenses > 0)
        {
            estimate = estimate with
            {
                Assumptions =
                [
                    .. estimate.Assumptions,
                    $"{businessExpenses:C0} of business expenses were subtracted from self-employment profit. Only costs of the business itself qualify; personal investment advice or money management fees are not deductible, "
                    + "although the part that is a cost of the business (for example setting up a SEP-IRA or solo 401(k) for it) can be. Confirm with a tax professional.",
                ],
            };
        }

        if (!hasIncomeInput && facts.ProjectedIncome > 0)
        {
            estimate = estimate with
            {
                Assumptions = [.. estimate.Assumptions, "Income was taken from your ledger deposits and treated as gross W-2 wages. If deposits are take-home pay, enter your gross wages instead."],
            };
        }

        // Paycheck withholding never shows up as a ledger debit, so a wage earner who hasn't entered it looks like they owe everything.
        var warnings = new List<string>();
        if (inputs.Wages > 0 && r.FederalPaidToDate is null && facts.FederalTaxPaid == 0 && profile.ExpectedFederalWithholding is null)
        {
            warnings.Add("No federal tax payments found. If your employer withholds tax, enter your year-to-date federal withholding (from a pay stub) "
                + "under 'Federal withholding + estimated payments so far'; otherwise the amount still due and the quarterly payments are overstated.");
        }

        return new TaxEstimateResponse(estimate, facts, inputs, !hasIncomeInput, warnings, SupportedYears, profile, deductions, saved is not null, TaxSuggestions.Build(inputs, estimate, today));
    }

    /// <summary>Share of the tax year that has elapsed: 1 for a finished year, 0 for a future one.</summary>
    internal static decimal YearFraction(int year, DateOnly today)
    {
        if (today.Year > year)
        {
            return 1m;
        }

        return today.Year < year ? 0m : (decimal)today.DayOfYear / (DateTime.IsLeapYear(year) ? 366 : 365);
    }

    public async Task<TaxProfile> GetProfileAsync(CancellationToken ct = default) =>
        (profiles is not null && tenant is not null ? await profiles.GetAsync(tenant.TenantId, ct) : null) ?? TaxProfile.Default;

    public Task SaveProfileAsync(TaxProfile profile, CancellationToken ct = default) =>
        profiles is not null && tenant is not null
            ? profiles.SaveAsync(tenant.TenantId, profile, ct)
            : throw new InvalidOperationException("Tax profile storage is not configured.");

    private async Task<(LedgerTaxFacts Facts, DeductionEstimate Deductions)> LoadFactsAsync(int year, DateOnly today, CancellationToken ct)
    {
        var from = new DateOnly(year, 1, 1);
        var yearEnd = new DateOnly(year, 12, 31);
        var to = today < yearEnd ? (today < from ? from.AddDays(-1) : today) : yearEnd;

        var accountEntities = await accounts.ListAsync(ct);
        var excluded = await AccountVisibility.ExcludedIdsAsync(accounts, null, ct);
        var catPaths = (await categories.ListAsync(ct)).Select(CategoryMapper.ToDto).ToDictionary(c => c.Id, c => c.Path);
        var typeById = accountEntities.ToDictionary(a => a.Id, a => a.AccountType.ToString());
        var investmentAccounts = accountEntities.Where(InvestmentExclusion.IsInvestmentAccount).Select(a => a.Id).ToHashSet();

        var loaded = await repo.ListAsync(null, from.AddDays(-TransferPadDays), to.AddDays(TransferPadDays), 0, TransactionQuota.ProcessingCap, ct);
        var dtos = loaded.Select(TransactionMapper.ToDto).Where(t => !excluded.Contains(t.AccountId)).ToList();
        var transfers = TransferDetector.Detect(dtos, typeById);

        decimal income = 0, federal = 0, state = 0;
        var debits = new List<(string, decimal)>();
        var read = 0;
        foreach (var t in dtos)
        {
            var date = t.PostedDate ?? t.EffectiveDate;
            if (date < from || date > to || !TransactionStatusExtensions.IsRealStatus(t.Status) || transfers.Contains(t.Id) || investmentAccounts.Contains(t.AccountId))
            {
                continue;
            }

            read++;
            var path = t.CategoryId is { } id && catPaths.TryGetValue(id, out var p) ? p : SpendingInsightsAnalyzer.Uncategorized;
            if (t.Direction == nameof(TransactionDirection.Credit))
            {
                if (!SpendingInsightsAnalyzer.IsNonSpending(path) && !InvestmentExclusion.IsInvestmentCategory(path) && !IsTax(path))
                {
                    income += t.Amount;
                }
            }
            else if (!path.StartsWith(FederalTaxPath, StringComparison.OrdinalIgnoreCase))
            {
                debits.Add((path, t.Amount));
                if (path.StartsWith(StateTaxPath, StringComparison.OrdinalIgnoreCase))
                {
                    state += t.Amount;
                }
            }
            else
            {
                federal += t.Amount;
            }
        }

        var facts = new LedgerTaxFacts(year, to, Round(income), Round(Project(income, from, to, yearEnd)), Round(federal), Round(state), read);
        return (facts, DeductionEstimator.Estimate(debits));
    }

    /// <summary>Tax refunds arrive as credits in a Taxes category; they are not earnings.</summary>
    private static bool IsTax(string path) => path.StartsWith("Taxes", StringComparison.OrdinalIgnoreCase);

    /// <summary>Straight-line annualisation of the year to date; a finished year is used as is.</summary>
    internal static decimal Project(decimal toDate, DateOnly from, DateOnly to, DateOnly yearEnd)
    {
        if (to >= yearEnd)
        {
            return toDate;
        }

        var elapsed = to.DayNumber - from.DayNumber + 1;
        var total = yearEnd.DayNumber - from.DayNumber + 1;
        // Under a month of data is too little to extrapolate from; report what we have rather than a wild multiple.
        return elapsed < 30 ? toDate : toDate * total / elapsed;
    }

    private static decimal Round(decimal v) => FlowLedger.Domain.ValueObjects.MoneyRounding.Round(v);
}
