namespace FlowLedger.Application.Features.Tax;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
internal enum PayFrequency { Weekly, BiWeekly, SemiMonthly, Monthly }

/// <summary>
/// The figures on one pay stub (year-to-date column plus the current period), typed in or read from a stub. Nothing here identifies anyone and
/// nothing is stored: the projector turns it into expected-annual figures the tax profile can use.
/// </summary>
internal sealed record PayStubProjectionRequest(
    DateOnly PayDate,                      // pay date of the stub, so we know how many paychecks are left in the year
    PayFrequency Frequency,
    decimal GrossYtd,
    decimal FederalTaxableWagesYtd,        // "Taxable earnings" year to date for federal withholding (about W-2 box 1 so far)
    decimal RetirementYtd,                 // 401(k) / 403(b) / HSA payroll deferrals
    decimal HealthAndOtherPreTaxYtd,       // section 125 premiums and other pre-tax benefit deductions (reduce income tax and FICA, not retirement)
    decimal FederalWithholdingYtd,
    decimal StateWithholdingYtd,
    decimal GrossPerPeriod,                // a typical regular paycheck going forward (leave out one-off bonuses)
    decimal RetirementPerPeriod,
    decimal HealthAndOtherPreTaxPerPeriod,
    decimal FederalWithholdingPerPeriod,
    decimal StateWithholdingPerPeriod,
    decimal ExtraGrossExpected = 0,        // bonuses you expect before year end that are not in the per-paycheck figure
    decimal OtherHouseholdWages = 0,       // a spouse's or second job's full-year gross wages
    decimal OtherHouseholdPreTax = 0,
    decimal OtherHouseholdFederalWithholding = 0)
{
    public (string Field, string Message)? Validate()
    {
        if (!Enum.IsDefined(Frequency))
        {
            return ("frequency", "Unknown pay frequency.");
        }

        if (PayDate.Year is < 2000 or > 2100)
        {
            return ("payDate", "Enter a pay date from 2000 to 2100.");
        }

        foreach (var (field, value) in new (string, decimal)[]
        {
            ("grossYtd", GrossYtd), ("federalTaxableWagesYtd", FederalTaxableWagesYtd), ("retirementYtd", RetirementYtd),
            ("healthAndOtherPreTaxYtd", HealthAndOtherPreTaxYtd), ("federalWithholdingYtd", FederalWithholdingYtd), ("stateWithholdingYtd", StateWithholdingYtd),
            ("grossPerPeriod", GrossPerPeriod), ("retirementPerPeriod", RetirementPerPeriod), ("healthAndOtherPreTaxPerPeriod", HealthAndOtherPreTaxPerPeriod),
            ("federalWithholdingPerPeriod", FederalWithholdingPerPeriod), ("stateWithholdingPerPeriod", StateWithholdingPerPeriod),
            ("extraGrossExpected", ExtraGrossExpected), ("otherHouseholdWages", OtherHouseholdWages), ("otherHouseholdPreTax", OtherHouseholdPreTax),
            ("otherHouseholdFederalWithholding", OtherHouseholdFederalWithholding),
        })
        {
            if (value is < 0 or > 100_000_000m)
            {
                return (field, "Enter an amount between 0 and 100,000,000.");
            }
        }

        return null;
    }
}

internal sealed record PayStubProjection(
    int Year,
    int PaychecksRemaining,
    decimal ProjectedGross,
    decimal ProjectedFederalTaxableWages,  // about W-2 box 1
    decimal ProjectedRetirement,
    decimal ProjectedHealthAndOtherPreTax,
    decimal ProjectedFederalWithholding,
    decimal ProjectedStateWithholding,
    TaxProfileIncomeSuggestion Suggested,
    IReadOnlyList<string> Notes);

/// <summary>The three profile fields the projection fills in, already combined with any other household income.</summary>
internal sealed record TaxProfileIncomeSuggestion(decimal ExpectedWages, decimal ExpectedPreTaxRetirement, decimal ExpectedFederalWithholding);

/// <summary>Projects a pay stub's year-to-date figures to the end of the year at the current per-paycheck run rate. Pure; no I/O.</summary>
internal static class PayStubProjector
{
    public static PayStubProjection Project(PayStubProjectionRequest r)
    {
        var year = r.PayDate.Year;
        var left = PaychecksAfter(r.PayDate, r.Frequency);

        var gross = r.GrossYtd + (left * r.GrossPerPeriod) + r.ExtraGrossExpected;
        var retirement = r.RetirementYtd + (left * r.RetirementPerPeriod);
        var benefits = r.HealthAndOtherPreTaxYtd + (left * r.HealthAndOtherPreTaxPerPeriod);
        var fedW = r.FederalWithholdingYtd + (left * r.FederalWithholdingPerPeriod);
        var stateW = r.StateWithholdingYtd + (left * r.StateWithholdingPerPeriod);

        // Box 1 so far, plus each future check's gross less its pre-tax deductions, plus bonuses (assumed taxable in full).
        var box1 = r.FederalTaxableWagesYtd
            + (left * Math.Max(0, r.GrossPerPeriod - r.RetirementPerPeriod - r.HealthAndOtherPreTaxPerPeriod))
            + r.ExtraGrossExpected;

        // The profile holds gross wages and total pre-tax deductions; the engine takes the second from the first, so wages = box 1 + deductions
        // keeps imputed income (such as excess group life) that is in box 1 but not in gross pay.
        var suggested = new TaxProfileIncomeSuggestion(
            Math.Round(box1 + retirement + benefits + r.OtherHouseholdWages, 2),
            Math.Round(retirement + benefits + r.OtherHouseholdPreTax, 2),
            Math.Round(fedW + r.OtherHouseholdFederalWithholding, 2));

        var notes = new List<string>
        {
            $"{left} more {r.Frequency.ToString().ToLowerInvariant()} paycheck(s) are projected through December 31 at the current per-paycheck figures.",
            "Withholding on bonuses is not projected; bonuses are usually withheld at a flat 22%, so add it to the withholding figure if you expect one.",
        };
        if (r.OtherHouseholdWages == 0)
        {
            notes.Add("No other household income was included. Add a spouse's or second job's figures if the estimate should cover them.");
        }

        return new PayStubProjection(
            year, left, R(gross), R(box1), R(retirement), R(benefits), R(fedW), R(stateW), suggested, notes);
    }

    /// <summary>Pay dates after <paramref name="payDate"/> that still fall in the same calendar year.</summary>
    internal static int PaychecksAfter(DateOnly payDate, PayFrequency frequency)
    {
        var end = new DateOnly(payDate.Year, 12, 31);
        var count = 0;
        switch (frequency)
        {
            case PayFrequency.Weekly:
            case PayFrequency.BiWeekly:
                var step = frequency == PayFrequency.Weekly ? 7 : 14;
                for (var d = payDate.AddDays(step); d <= end; d = d.AddDays(step))
                {
                    count++;
                }

                break;
            case PayFrequency.SemiMonthly:
                for (var m = payDate.Month; m <= 12; m++)
                {
                    var fifteenth = new DateOnly(payDate.Year, m, 15);
                    var last = new DateOnly(payDate.Year, m, DateTime.DaysInMonth(payDate.Year, m));
                    count += (fifteenth > payDate ? 1 : 0) + (last > payDate ? 1 : 0);
                }

                break;
            default:
                for (var m = payDate.Month; m <= 12; m++)
                {
                    count += new DateOnly(payDate.Year, m, DateTime.DaysInMonth(payDate.Year, m)) > payDate ? 1 : 0;
                }

                break;
        }

        return count;
    }

    private static decimal R(decimal v) => Math.Round(v, 2);
}
