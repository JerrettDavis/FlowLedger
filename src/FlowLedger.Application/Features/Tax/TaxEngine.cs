using FlowLedger.Domain.ValueObjects;

namespace FlowLedger.Application.Features.Tax;

/// <summary>Everything the estimator needs for one tax year. All amounts are annual, in dollars.</summary>
internal sealed record TaxInputs(
    int Year,
    FilingStatus FilingStatus,
    decimal Wages,                       // gross W-2 wages (before any payroll deductions)
    decimal PreTaxRetirement,            // 401(k)/403(b)/HSA payroll deferrals that reduce taxable wages (not FICA wages)
    decimal SelfEmploymentNetIncome,     // net profit (Schedule C / 1099 income minus business expenses)
    decimal OtherOrdinaryIncome,         // interest, ordinary dividends, taxable retirement distributions, etc.
    decimal LongTermCapitalGains,        // net long-term gains + qualified dividends
    decimal ItemizedDeductions,          // used only when larger than the standard deduction
    int QualifyingChildren,              // children under 17 for the child tax credit
    decimal StateRatePercent,            // rough flat state effective rate on AGI (0 when none)
    decimal FederalPaidToDate,           // withholding + estimated payments already made toward federal income/SE tax
    decimal? PriorYearTotalTax = null,   // for the prior-year safe harbor
    int Age65Count = 0,                  // taxpayer and spouse aged 65+ (each adds to the standard deduction)
    ItemizedCandidates? Candidates = null, // spend found in tax-relevant categories; used when ItemizedDeductions is 0
    decimal DependentCareExpenses = 0,   // annual child / dependent care costs paid so a provider could work, for the care credit
    decimal? PriorYearAgi = null);       // last year's AGI, which decides whether the 110% safe harbor applies

/// <summary>Year-to-date spend in categories that can be itemized. State and local taxes are before the cap; medical is before the AGI floor.</summary>
internal sealed record ItemizedCandidates(decimal MortgageInterest, decimal StateLocalTaxes, decimal Charity, decimal Medical);

internal sealed record TaxLine(string Label, decimal Amount, string? Note = null);

internal sealed record QuarterlyPayment(DateOnly DueDate, decimal Amount, bool Past);

internal sealed record TaxEstimate(
    int Year,
    FilingStatus FilingStatus,
    decimal GrossIncome,
    decimal AdjustedGrossIncome,
    decimal Deduction,
    bool Itemizing,
    decimal TaxableIncome,
    decimal MarginalRate,
    decimal IncomeTax,
    decimal SelfEmploymentTax,
    decimal AdditionalMedicareTax,
    decimal NetInvestmentIncomeTax,
    decimal ChildTaxCredit,
    decimal FicaWithheld,
    decimal StateTax,
    decimal TotalTax,
    decimal EffectiveRate,
    decimal FederalLiability,            // income + SE + additional Medicare + NIIT - credits (what the return settles)
    decimal FederalPaidToDate,
    decimal FederalRemaining,            // may be negative (refund)
    decimal SafeHarborRequired,          // annual payments needed to avoid the underpayment penalty
    decimal EstimatedPaymentRemaining,   // still to pay toward the safe harbor
    IReadOnlyList<QuarterlyPayment> Quarterly,
    IReadOnlyList<TaxLine> Lines,
    IReadOnlyList<string> Assumptions,
    string Disclaimer,
    IReadOnlyList<TaxLine> ItemizedBreakdown,
    decimal AdditionalStandardDeduction,
    decimal QbiDeduction,
    decimal DependentCareCredit);

/// <summary>
/// Pure US federal individual income tax estimator (no I/O). Uses published IRS parameters from <see cref="TaxYearParameters"/>;
/// it is an estimate for planning, not a return. Modelled beyond the basics: the qualified business income (QBI) deduction below the
/// income threshold and the child and dependent care credit. Not modelled: AMT, credits other than those two and the child tax credit,
/// above-the-line adjustments other than half of self-employment tax, and state specifics (a flat user-supplied rate is applied).
/// </summary>
internal static class TaxEngine
{
    public const string Disclaimer =
        "Estimate for planning only, based on published IRS figures and the numbers you entered. Not tax advice and not a return. "
        + "It omits AMT and most credits, so confirm with a tax professional or IRS Form 1040-ES worksheets before paying.";

    private const decimal SeEarningsFactor = 0.9235m;
    private const decimal SeSocialSecurityRate = 0.124m;
    private const decimal SeMedicareRate = 0.029m;
    private const decimal SeMinimum = 400m;
    private const decimal SafeHarborCurrentYear = 0.90m;
    private const decimal HighIncomeThreshold = 150_000m;

    public static TaxEstimate Estimate(TaxInputs i, DateOnly asOf)
    {
        var p = TaxYearParameters.For(i.Year) ?? throw new ArgumentOutOfRangeException(nameof(i), $"Tax year {i.Year} is not supported.");
        var s = p.Status[i.FilingStatus];

        var wages = Math.Max(0, i.Wages);
        var deferrals = Math.Clamp(i.PreTaxRetirement, 0, wages);
        var se = i.SelfEmploymentNetIncome; // a loss is allowed: it offsets other income
        var other = Math.Max(0, i.OtherOrdinaryIncome);
        var gains = Math.Max(0, i.LongTermCapitalGains);

        // Self-employment tax (Schedule SE): 92.35% of net profit; Social Security part shares the wage base with W-2 wages.
        var seEarnings = se > 0 ? se * SeEarningsFactor : 0m;
        var seTax = 0m;
        if (seEarnings >= SeMinimum)
        {
            var ssRoom = Math.Max(0, p.SocialSecurityWageBase - wages);
            seTax = (Math.Min(seEarnings, ssRoom) * SeSocialSecurityRate) + (seEarnings * SeMedicareRate);
        }

        var halfSe = seTax / 2m;

        var agi = wages - deferrals + se - halfSe + other + gains;
        var gross = wages + se + other + gains;
        var married = i.FilingStatus is FilingStatus.MarriedFilingJointly or FilingStatus.MarriedFilingSeparately;
        var extraStandard = Math.Clamp(i.Age65Count, 0, 2) * (married ? p.AdditionalStandardMarried : p.AdditionalStandardUnmarried);
        var standard = s.StandardDeduction + extraStandard;
        var (itemized, breakdown) = i.ItemizedDeductions > 0
            ? (i.ItemizedDeductions, [new TaxLine("Itemized deductions you entered", R(i.ItemizedDeductions))])
            : AutoItemized(p, i.FilingStatus, i.Candidates, agi);
        var itemizing = itemized > standard;
        var deduction = itemizing ? itemized : standard;
        var taxableBeforeQbi = Math.Max(0, agi - deduction);
        var (qbi, qbiNote) = QbiDeduction(s, se - halfSe, taxableBeforeQbi, gains);
        var taxable = Math.Max(0, taxableBeforeQbi - qbi);

        var preferential = Math.Min(gains, taxable);
        var ordinary = taxable - preferential;
        var ordinaryTax = BracketTax(s.Brackets, ordinary);
        var gainsTax = CapitalGainsTax(s, ordinary, preferential);

        var careCredit = DependentCareCredit(i, agi, ordinaryTax + gainsTax);
        var childCredit = ChildCredit(p, s, i.QualifyingChildren, agi, ordinaryTax + gainsTax - careCredit);
        var incomeTax = ordinaryTax + gainsTax - careCredit - childCredit;

        var addlMedicare = TaxYearParameters.AdditionalMedicareRate * Math.Max(0, wages + seEarnings - s.AdditionalMedicareThreshold);
        var niit = TaxYearParameters.NetInvestmentIncomeRate * Math.Min(other + gains, Math.Max(0, agi - s.NetInvestmentIncomeThreshold));

        var fica = (Math.Min(wages, p.SocialSecurityWageBase) * TaxYearParameters.SocialSecurityRate) + (wages * TaxYearParameters.MedicareRate);
        var state = Math.Max(0, agi) * Math.Clamp(i.StateRatePercent, 0, 20) / 100m;

        var federal = incomeTax + seTax + addlMedicare + niit;
        var total = federal + fica + state;
        var paid = Math.Max(0, i.FederalPaidToDate);
        var remaining = federal - paid;

        var marginal = ordinary > 0 ? s.Brackets.Last(b => ordinary > b.Floor).Rate : s.Brackets[0].Rate;

        var (required, due) = SafeHarbor(i, agi, federal, paid, asOf);

        var lines = new List<TaxLine>
        {
            new("Federal income tax", R(incomeTax), CreditsNote(childCredit, careCredit, qbi)),
            new("Self-employment tax", R(seTax), seTax > 0 ? "Social Security + Medicare, both halves" : null),
            new("Additional Medicare tax", R(addlMedicare)),
            new("Net investment income tax", R(niit)),
            new("Social Security + Medicare (payroll)", R(fica), "normally withheld by your employer"),
            new("State income tax (rough)", R(state), i.StateRatePercent > 0 ? $"flat {i.StateRatePercent:0.##}% of AGI" : "no state rate entered"),
        };

        var assumptions = new List<string>
        {
            $"Tax year {i.Year}, {i.FilingStatus}; {(itemizing ? "itemized" : "standard")} deduction of {Money(deduction)}"
                + (itemizing ? $" (standard would be {Money(standard)})." : breakdown.Count > 0 ? $" (your itemizable categories total {Money(itemized)})." : "."),
            "Long-term gains and qualified dividends are taxed at 0/15/20% stacked on top of ordinary income.",
            "Child tax credit and child and dependent care credit are applied non-refundably; the child credit phases out above the statutory income threshold.",
            "Payroll tax is shown for the full picture but is assumed already withheld; it is not part of what is still due.",
        };
        if (qbiNote is not null)
        {
            assumptions.Add(qbiNote);
        }

        if (careCredit > 0)
        {
            assumptions.Add($"Care credit uses up to {Money(CareCap(i))} of care costs at {CareRate(agi) * 100:0}%, assumes the children are under 13 and that both spouses earn at least that much. "
                + (i.Year >= 2026 ? "2026 law raises the rate at lower incomes; this uses the 2025 schedule." : ""));
        }

        if (i.PriorYearTotalTax is > 0)
        {
            assumptions.Add(i.PriorYearAgi is null
                ? "The 110% prior-year safe harbor applies when last year's AGI was over $150,000; enter last year's AGI in your tax profile (this year's AGI is used as a stand-in)."
                : $"Prior-year safe harbor uses {(i.PriorYearAgi > HighIncomeThreshold ? "110%" : "100%")} of last year's tax because last year's AGI was {Money(i.PriorYearAgi.Value)}.");
        }

        if (i.StateRatePercent <= 0)
        {
            assumptions.Add("No state tax included; enter a rate if your state taxes income.");
        }

        return new TaxEstimate(
            i.Year, i.FilingStatus, R(gross), R(agi), R(deduction), itemizing, R(taxable), marginal,
            R(incomeTax), R(seTax), R(addlMedicare), R(niit), R(childCredit), R(fica), R(state),
            R(total), gross > 0 ? Math.Round(total / gross, 4, MidpointRounding.AwayFromZero) : 0m,
            R(federal), R(paid), R(remaining), R(required), R(Math.Max(0, required - paid)), due, lines, assumptions, Disclaimer,
            breakdown, R(extraStandard), R(qbi), R(careCredit));
    }

    private static string? CreditsNote(decimal child, decimal care, decimal qbi)
    {
        var parts = new List<string>();
        if (child > 0)
        {
            parts.Add($"a {Money(child)} child tax credit");
        }

        if (care > 0)
        {
            parts.Add($"a {Money(care)} child and dependent care credit");
        }

        if (qbi > 0)
        {
            parts.Add($"a {Money(qbi)} business income deduction");
        }

        return parts.Count == 0 ? null : "after " + string.Join(" and ", parts);
    }

    /// <summary>
    /// Qualified business income deduction: 20% of net self-employment profit (after half of SE tax), capped at 20% of taxable income
    /// excluding gains. Only applied at or below the income threshold, which is the start of the 32% bracket (the statutory threshold
    /// matches it for every filing status); above it the wage and property limits apply and this estimate leaves the deduction out.
    /// </summary>
    private static (decimal Deduction, string? Note) QbiDeduction(StatusParameters s, decimal qbiIncome, decimal taxableBeforeQbi, decimal gains)
    {
        if (qbiIncome <= 0)
        {
            return (0m, null);
        }

        if (taxableBeforeQbi > s.Brackets[4].Floor)
        {
            return (0m, "Your income is above the threshold where the business income deduction needs wage and property limits; none is included.");
        }

        var deduction = Math.Min(0.20m * qbiIncome, 0.20m * Math.Max(0, taxableBeforeQbi - gains));
        return (deduction, "Business income deduction is 20% of self-employment profit (assumes a qualifying trade, not a specified service business).");
    }

    private static decimal CareCap(TaxInputs i) => Math.Min(Math.Max(0, i.QualifyingChildren), 2) >= 2 ? 6_000m : 3_000m;

    /// <summary>35% of care costs at low income, dropping 1 point per $2,000 of AGI over $15,000 to a 20% floor.</summary>
    private static decimal CareRate(decimal agi) => Math.Max(0.20m, 0.35m - (Math.Ceiling(Math.Max(0, agi - 15_000m) / 2_000m) * 0.01m));

    private static decimal DependentCareCredit(TaxInputs i, decimal agi, decimal taxBeforeCredits)
    {
        if (i.FilingStatus == FilingStatus.MarriedFilingSeparately || i.QualifyingChildren <= 0 || i.DependentCareExpenses <= 0)
        {
            return 0m;
        }

        var qualified = Math.Min(i.DependentCareExpenses, CareCap(i));
        return Math.Min(qualified * CareRate(agi), Math.Max(0, taxBeforeCredits));
    }

    /// <summary>
    /// Itemized total from the categories found in the ledger: mortgage interest, state/local taxes up to the SALT cap (which shrinks for high
    /// income), charity up to 60% of AGI, and medical above 7.5% of AGI.
    /// </summary>
    private static (decimal Total, IReadOnlyList<TaxLine> Lines) AutoItemized(TaxYearParameters p, FilingStatus status, ItemizedCandidates? c, decimal agi)
    {
        if (c is null)
        {
            return (0m, []);
        }

        var half = status == FilingStatus.MarriedFilingSeparately ? 0.5m : 1m;
        var saltCap = Math.Max(TaxYearParameters.SaltFloor * half,
            (p.SaltCap * half) - (TaxYearParameters.SaltPhaseDownRate * Math.Max(0, agi - (p.SaltPhaseDownThreshold * half))));
        var salt = Math.Min(Math.Max(0, c.StateLocalTaxes), saltCap);
        var charity = Math.Min(Math.Max(0, c.Charity), TaxYearParameters.CharityAgiLimit * Math.Max(0, agi));
        var medical = Math.Max(0, Math.Max(0, c.Medical) - (TaxYearParameters.MedicalFloorRate * Math.Max(0, agi)));
        var mortgage = Math.Max(0, c.MortgageInterest);

        var lines = new List<TaxLine>();
        if (mortgage > 0)
        {
            lines.Add(new TaxLine("Mortgage interest", R(mortgage)));
        }

        if (c.StateLocalTaxes > 0)
        {
            lines.Add(new TaxLine("State and local taxes", R(salt), c.StateLocalTaxes > saltCap ? $"capped at {Money(saltCap)} (you paid {Money(c.StateLocalTaxes)})" : null));
        }

        if (c.Charity > 0)
        {
            lines.Add(new TaxLine("Charitable gifts", R(charity), c.Charity > charity ? "limited to 60% of AGI" : null));
        }

        if (c.Medical > 0)
        {
            lines.Add(new TaxLine("Medical expenses above 7.5% of AGI", R(medical), medical == 0 ? $"you spent {Money(c.Medical)}, below the floor" : null));
        }

        return (mortgage + salt + charity + medical, lines);
    }

    /// <summary>Marginal bracket math: sum of (slice of income in each bracket) × rate.</summary>
    internal static decimal BracketTax(IReadOnlyList<Bracket> brackets, decimal taxable)
    {
        decimal tax = 0;
        for (var n = 0; n < brackets.Count; n++)
        {
            var floor = brackets[n].Floor;
            var ceiling = n + 1 < brackets.Count ? brackets[n + 1].Floor : decimal.MaxValue;
            if (taxable <= floor)
            {
                break;
            }

            tax += (Math.Min(taxable, ceiling) - floor) * brackets[n].Rate;
        }

        return tax;
    }

    private static decimal CapitalGainsTax(StatusParameters s, decimal ordinary, decimal gains)
    {
        if (gains <= 0)
        {
            return 0m;
        }

        var zero = Math.Clamp(s.CapitalGainsZeroCeiling - ordinary, 0, gains);
        var fifteen = Math.Clamp(s.CapitalGainsFifteenCeiling - (ordinary + zero), 0, gains - zero);
        var twenty = gains - zero - fifteen;
        return (fifteen * 0.15m) + (twenty * 0.20m);
    }

    private static decimal ChildCredit(TaxYearParameters p, StatusParameters s, int children, decimal agi, decimal taxBeforeCredit)
    {
        if (children <= 0)
        {
            return 0m;
        }

        var credit = Math.Min(children, 20) * p.ChildTaxCredit;
        var over = Math.Max(0, agi - s.ChildCreditPhaseOutStart);
        var reduction = Math.Ceiling(over / 1000m) * TaxYearParameters.ChildCreditPhaseOutStep;
        return Math.Min(Math.Max(0, credit - reduction), taxBeforeCredit);
    }

    private static (decimal Required, IReadOnlyList<QuarterlyPayment> Schedule) SafeHarbor(
        TaxInputs i, decimal agi, decimal federal, decimal paid, DateOnly asOf)
    {
        var current = federal * SafeHarborCurrentYear;
        var highIncome = (i.PriorYearAgi ?? agi) > (i.FilingStatus == FilingStatus.MarriedFilingSeparately ? HighIncomeThreshold / 2 : HighIncomeThreshold);
        var required = current;
        if (i.PriorYearTotalTax is { } prior && prior > 0)
        {
            required = Math.Min(current, prior * (highIncome ? 1.10m : 1.00m));
        }

        var dates = new[]
        {
            new DateOnly(i.Year, 4, 15), new DateOnly(i.Year, 6, 15), new DateOnly(i.Year, 9, 15), new DateOnly(i.Year + 1, 1, 15),
        };
        var future = dates.Where(d => d >= asOf).ToList();
        var shortfall = Math.Max(0, required - paid);
        var each = future.Count > 0 ? MoneyRounding.Round(shortfall / future.Count) : 0m;
        var schedule = dates.Select(d => new QuarterlyPayment(d, d >= asOf ? each : 0m, d < asOf)).ToList();
        return (required, schedule);
    }

    private static decimal R(decimal v) => MoneyRounding.Round(v);

    private static string Money(decimal v) => v.ToString("C0", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
}
