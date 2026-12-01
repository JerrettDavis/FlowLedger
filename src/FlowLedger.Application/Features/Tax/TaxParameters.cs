namespace FlowLedger.Application.Features.Tax;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
internal enum FilingStatus { Single, MarriedFilingJointly, MarriedFilingSeparately, HeadOfHousehold }

/// <summary>One marginal bracket: <paramref name="Rate"/> applies to taxable income above <paramref name="Floor"/>.</summary>
internal readonly record struct Bracket(decimal Floor, decimal Rate);

/// <summary>Per-filing-status figures for one tax year.</summary>
internal sealed record StatusParameters(
    decimal StandardDeduction,
    IReadOnlyList<Bracket> Brackets,
    decimal CapitalGainsZeroCeiling,     // 0% long-term rate applies to taxable income up to this
    decimal CapitalGainsFifteenCeiling,  // 15% up to this, 20% above
    decimal AdditionalMedicareThreshold, // 0.9% on earnings above (statutory, not indexed)
    decimal NetInvestmentIncomeThreshold, // 3.8% NIIT on the lesser of NII or MAGI above (statutory, not indexed)
    decimal ChildCreditPhaseOutStart);   // $50 per $1,000 over (statutory, not indexed)

/// <summary>
/// Published IRS figures for one tax year. Public inflation-adjusted constants only, no personal data.
/// Sources: 2025 = IRS Rev. Proc. 2024-40 as amended by Pub. L. 119-21 (standard deduction, child credit) and irs.gov rates page;
/// 2026 = Rev. Proc. 2025-32 (IR-2025-103). Social Security wage bases are SSA announcements.
/// </summary>
internal sealed record TaxYearParameters(
    int Year,
    decimal SocialSecurityWageBase,
    decimal ChildTaxCredit,
    IReadOnlyDictionary<FilingStatus, StatusParameters> Status,
    decimal AdditionalStandardUnmarried,  // per taxpayer aged 65+ (Single / Head of household)
    decimal AdditionalStandardMarried,    // per taxpayer aged 65+ (married filing jointly or separately)
    decimal SaltCap,                      // state and local tax itemized-deduction cap (Pub. L. 119-21); halved when married filing separately
    decimal SaltPhaseDownThreshold)       // MAGI above which the cap shrinks by 30% of the excess, to a $10,000 floor
{
    public const decimal SaltPhaseDownRate = 0.30m;
    public const decimal SaltFloor = 10_000m;
    public const decimal MedicalFloorRate = 0.075m;
    public const decimal CharityAgiLimit = 0.60m;

    public const decimal SocialSecurityRate = 0.062m;   // employee share; self-employed pay both halves
    public const decimal MedicareRate = 0.0145m;        // employee share
    public const decimal AdditionalMedicareRate = 0.009m;
    public const decimal NetInvestmentIncomeRate = 0.038m;
    public const decimal ChildCreditPhaseOutStep = 50m; // per $1,000 (or part) over the threshold

    public static IReadOnlyList<int> SupportedYears { get; } = [2025, 2026];

    public static TaxYearParameters? For(int year) => year switch { 2025 => Y2025, 2026 => Y2026, _ => null };

    private static Bracket[] B(params (decimal Floor, decimal Rate)[] b) => [.. b.Select(x => new Bracket(x.Floor, x.Rate))];

    private static readonly decimal[] Rates = [0.10m, 0.12m, 0.22m, 0.24m, 0.32m, 0.35m, 0.37m];

    private static Bracket[] Ladder(params decimal[] floorsAfterZero)
    {
        var all = new List<(decimal, decimal)> { (0m, Rates[0]) };
        for (var i = 0; i < floorsAfterZero.Length; i++)
        {
            all.Add((floorsAfterZero[i], Rates[i + 1]));
        }

        return B([.. all]);
    }

    private static readonly TaxYearParameters Y2025 = new(
        2025, 176_100m, 2_200m,
        new Dictionary<FilingStatus, StatusParameters>
        {
            [FilingStatus.Single] = new(15_750m, Ladder(11_925m, 48_475m, 103_350m, 197_300m, 250_525m, 626_350m), 48_350m, 533_400m, 200_000m, 200_000m, 200_000m),
            [FilingStatus.MarriedFilingJointly] = new(31_500m, Ladder(23_850m, 96_950m, 206_700m, 394_600m, 501_050m, 751_600m), 96_700m, 600_050m, 250_000m, 250_000m, 400_000m),
            [FilingStatus.MarriedFilingSeparately] = new(15_750m, Ladder(11_925m, 48_475m, 103_350m, 197_300m, 250_525m, 375_800m), 48_350m, 300_000m, 125_000m, 125_000m, 200_000m),
            [FilingStatus.HeadOfHousehold] = new(23_625m, Ladder(17_000m, 64_850m, 103_350m, 197_300m, 250_500m, 626_350m), 64_750m, 566_700m, 200_000m, 200_000m, 200_000m),
        },
        2_000m, 1_600m, 40_000m, 500_000m);

    private static readonly TaxYearParameters Y2026 = new(
        2026, 184_500m, 2_200m,
        new Dictionary<FilingStatus, StatusParameters>
        {
            [FilingStatus.Single] = new(16_100m, Ladder(12_400m, 50_400m, 105_700m, 201_775m, 256_225m, 640_600m), 49_450m, 545_500m, 200_000m, 200_000m, 200_000m),
            [FilingStatus.MarriedFilingJointly] = new(32_200m, Ladder(24_800m, 100_800m, 211_400m, 403_550m, 512_450m, 768_700m), 98_900m, 613_700m, 250_000m, 250_000m, 400_000m),
            [FilingStatus.MarriedFilingSeparately] = new(16_100m, Ladder(12_400m, 50_400m, 105_700m, 201_775m, 256_225m, 384_350m), 49_450m, 306_850m, 125_000m, 125_000m, 200_000m),
            [FilingStatus.HeadOfHousehold] = new(24_150m, Ladder(17_700m, 67_450m, 105_700m, 201_750m, 256_200m, 640_600m), 66_200m, 579_600m, 200_000m, 200_000m, 200_000m),
        },
        // 2026 additional deduction per Tax Foundation citing Rev. Proc. 2025-32; the 2026 SALT cap and threshold are the statutory 2025
        // figures raised 1% (Pub. L. 119-21) and not yet confirmed against IRS text.
        2_050m, 1_650m, 40_400m, 505_000m);
}
