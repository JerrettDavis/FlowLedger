namespace FlowLedger.Application.Features.Tax;

/// <summary>
/// One thing a person could do about their tax picture. <see cref="Amount"/> is the dollars involved (a payment, a contribution, a purchase)
/// and <see cref="EstimatedSavings"/> is the federal plus rough state tax it would remove, found by re-running the estimate with that change.
/// </summary>
internal sealed record TaxSuggestion(
    string Kind,                 // Payment | Withholding | Retirement | DependentCare | SelfEmployedRetirement | BusinessPurchase | Charity
    string Title,
    string Detail,
    decimal? Amount = null,
    decimal? EstimatedSavings = null,
    DateOnly? By = null);

/// <summary>
/// Turns an estimate into planning ideas: pay, adjust withholding, contribute to retirement accounts, time deductible purchases and gifts.
/// Pure and deterministic; savings come from re-running <see cref="TaxEngine"/> with the change, not from a rule of thumb. Only the
/// current tax year gets suggestions, because a finished year can no longer be acted on and a future year has no income to react to.
/// </summary>
internal static class TaxSuggestions
{
    /// <summary>Contribution and plan limits that matter for the ideas below. Public IRS figures; 2026 are from the IRS November 2025 notices and not re-read from IRS text.</summary>
    internal sealed record SavingsLimits(decimal Elective401k, decimal DependentCareFsa, decimal SepRate);

    private static readonly Dictionary<int, SavingsLimits> Limits = new()
    {
        [2025] = new(23_500m, 5_000m, 0.20m),
        [2026] = new(24_500m, 7_500m, 0.20m),
    };

    private const decimal MinMeaningfulSavings = 50m;
    private const int MinWithholdingDaysLeft = 56;
    private const decimal FicaEmployeeRate = 0.0765m;

    public static IReadOnlyList<TaxSuggestion> Build(TaxInputs i, TaxEstimate e, DateOnly today)
    {
        var list = new List<TaxSuggestion>();
        if (e.Year != today.Year || !Limits.TryGetValue(e.Year, out var limits))
        {
            return list;
        }

        var yearEnd = new DateOnly(e.Year, 12, 31);
        var daysLeft = yearEnd.DayNumber - today.DayNumber;
        var statePct = Math.Clamp(i.StateRatePercent, 0, 20) / 100m;

        AddPayment(list, e, today);
        AddWithholding(list, i, e, daysLeft, yearEnd);
        AddRetirement(list, i, e, limits, today, yearEnd);
        AddSelfEmployed(list, i, e, limits, today, yearEnd);
        AddDependentCare(list, i, e, limits, statePct);
        AddCharity(list, i, e, yearEnd);

        return [.. list.OrderByDescending(s => s.Kind == "Payment").ThenByDescending(s => s.EstimatedSavings ?? 0m)];
    }

    private static void AddPayment(List<TaxSuggestion> list, TaxEstimate e, DateOnly today)
    {
        if (e.EstimatedPaymentRemaining <= 0)
        {
            if (e.FederalRemaining > 0)
            {
                list.Add(new("Payment", $"Set aside {Money(e.FederalRemaining)} for filing",
                    "Your payments already meet the safe harbor, so no penalty is due, but you will still owe this when you file. Keep it in savings until then.",
                    e.FederalRemaining));
            }

            return;
        }

        var next = e.Quarterly.FirstOrDefault(q => !q.Past && q.Amount > 0);
        if (next is not null)
        {
            list.Add(new("Payment", $"Make an estimated payment of {Money(next.Amount)} by {next.DueDate:MMM d}",
                $"You still need {Money(e.EstimatedPaymentRemaining)} to reach the safe harbor ({Money(e.SafeHarborRequired)}). Paying through IRS Direct Pay or Form 1040-ES avoids an underpayment penalty.",
                next.Amount, null, next.DueDate));
            return;
        }

        list.Add(new("Payment", $"Pay {Money(e.EstimatedPaymentRemaining)} as soon as you can",
            "Every scheduled payment date has passed and you are below the safe harbor, so a penalty accrues until you pay. Paying now stops it growing.",
            e.EstimatedPaymentRemaining));
    }

    private static void AddWithholding(List<TaxSuggestion> list, TaxInputs i, TaxEstimate e, int daysLeft, DateOnly yearEnd)
    {
        // Too few paychecks left and the per-week amount is absurd; an estimated payment (above) is the right tool then.
        if (i.Wages <= 0 || daysLeft < MinWithholdingDaysLeft)
        {
            return;
        }

        if (e.FederalRemaining > 100)
        {
            var weeks = (int)Math.Ceiling(daysLeft / 7m);
            list.Add(new("Withholding", $"Raise paycheck withholding by about {Money(e.FederalRemaining / weeks)} a week",
                $"You are on track to owe {Money(e.FederalRemaining)}. Extra withholding (Form W-4 step 4c) is treated as paid evenly all year, so it also cures earlier shortfalls, "
                + $"unlike a late estimated payment. Spread over the {weeks} weeks left; ask payroll to change it before {yearEnd:MMM d}.",
                e.FederalRemaining, null, yearEnd));
        }
        else if (e.FederalRemaining < -1_000)
        {
            list.Add(new("Withholding", $"Lower withholding: you are on track for a {Money(-e.FederalRemaining)} refund",
                "A large refund is an interest-free loan to the IRS. Update your W-4 (step 4b or the IRS withholding estimator) and invest or save that money through the year instead.",
                -e.FederalRemaining));
        }
    }

    private static void AddRetirement(List<TaxSuggestion> list, TaxInputs i, TaxEstimate e, SavingsLimits limits, DateOnly today, DateOnly yearEnd)
    {
        if (i.Wages <= 0 || e.MarginalRate < 0.22m)
        {
            return;
        }

        var room = limits.Elective401k - Math.Max(0, i.PreTaxRetirement);
        if (room <= 0)
        {
            return;
        }

        var amount = Math.Min(room, 5_000m);
        var saved = Savings(i, today, i with { PreTaxRetirement = i.PreTaxRetirement + amount });
        if (saved < MinMeaningfulSavings)
        {
            return;
        }

        list.Add(new("Retirement", $"Consider {Money(amount)} more into a 401(k) or other pre-tax plan",
            $"Each pre-tax dollar saves about {Ratio(e.MarginalRate + (i.StateRatePercent / 100m))} in tax at your {e.MarginalRate:0%} bracket. The {e.Year} employee limit is {Money(limits.Elective401k)}; "
            + "the amount you entered for pre-tax contributions may include health premiums, so you could have more room than shown. Payroll deferrals only count if they come out of a paycheck before December 31.",
            amount, saved, yearEnd));
    }

    private static void AddSelfEmployed(List<TaxSuggestion> list, TaxInputs i, TaxEstimate e, SavingsLimits limits, DateOnly today, DateOnly yearEnd)
    {
        var profit = i.SelfEmploymentNetIncome;
        if (profit <= 400m)
        {
            return;
        }

        var contribution = Math.Round(limits.SepRate * Math.Max(0, profit - (e.SelfEmploymentTax / 2m)), 0);
        var sepSaved = contribution >= 100m ? SavingsFromProfit(i, today, contribution) : 0m;
        if (sepSaved >= MinMeaningfulSavings)
        {
            list.Add(new("SelfEmployedRetirement", $"Open a SEP-IRA or solo 401(k) and put in up to {Money(contribution)}",
                "Self-employed retirement contributions come off your business income. A SEP-IRA can be opened and funded up to your filing deadline, so there is no rush before year end.",
                contribution, sepSaved));
        }

        var thousand = SavingsFromProfit(i, today, 1_000m);
        if (thousand >= 10m)
        {
            list.Add(new("BusinessPurchase", "Time business purchases before year end",
                $"Equipment, software and supplies you buy and start using by {yearEnd:MMM d} are deductible against your {Money(profit)} of business profit "
                + $"(Section 179 / bonus depreciation for larger items). Each {Money(1_000m)} of genuine business spending saves about {Money(thousand)}. Only buy what the business needs.",
                1_000m, thousand, yearEnd));
        }
    }

    private static void AddDependentCare(List<TaxSuggestion> list, TaxInputs i, TaxEstimate e, SavingsLimits limits, decimal statePct)
    {
        if (i.DependentCareExpenses <= 0 || i.Wages <= 0 || e.MarginalRate < 0.22m)
        {
            return;
        }

        var fsa = Math.Min(i.DependentCareExpenses, limits.DependentCareFsa);
        // Pre-tax dollars skip income tax, state tax and payroll tax, but they stop counting toward the care credit, so net out the credit now being earned.
        var gross = fsa * (e.MarginalRate + statePct + FicaEmployeeRate);
        var saved = Math.Max(0m, gross - e.DependentCareCredit);
        if (saved < MinMeaningfulSavings)
        {
            return;
        }

        list.Add(new("DependentCare", $"Ask about a dependent care FSA (up to {Money(limits.DependentCareFsa)})",
            $"If your employer offers one, putting {Money(fsa)} of care costs through it pays them with pre-tax money, saving income and payroll tax. It replaces the care credit you take now ({Money(e.DependentCareCredit)}), so the net gain is shown. "
            + "Elections are made at open enrollment, so this is a plan for next year.",
            fsa, Math.Round(saved, 0)));
    }

    private static void AddCharity(List<TaxSuggestion> list, TaxInputs i, TaxEstimate e, DateOnly yearEnd)
    {
        if (e.Itemizing || i.Candidates is not { } c)
        {
            return;
        }

        var near = c.MortgageInterest + Math.Min(c.StateLocalTaxes, 10_000m) + c.Charity + c.Medical;
        if (near < 0.5m * e.Deduction)
        {
            return;
        }

        list.Add(new("Charity", "You are close to itemizing: consider bunching gifts",
            $"Your itemizable spending is about {Money(near)} against a {Money(e.Deduction)} standard deduction. Giving two years of donations in one year (a donor-advised fund works well), "
            + $"made by {yearEnd:MMM d}, can lift you over it so the gifts actually reduce tax.",
            null, null, yearEnd));
    }

    /// <summary>Federal plus rough state tax removed by the change: the estimate re-run with <paramref name="changed"/> against the original inputs.</summary>
    private static decimal Savings(TaxInputs original, DateOnly today, TaxInputs changed)
    {
        var before = TaxEngine.Estimate(original, today);
        var after = TaxEngine.Estimate(changed, today);
        return Math.Round(Math.Max(0m, (before.FederalLiability + before.StateTax) - (after.FederalLiability + after.StateTax)), 0);
    }

    private static decimal SavingsFromProfit(TaxInputs i, DateOnly today, decimal deduction) =>
        Savings(i, today, i with { SelfEmploymentNetIncome = i.SelfEmploymentNetIncome - deduction });

    private static string Money(decimal v) => v.ToString("C0", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

    private static string Ratio(decimal v) => v.ToString("0.#%", System.Globalization.CultureInfo.InvariantCulture);
}
