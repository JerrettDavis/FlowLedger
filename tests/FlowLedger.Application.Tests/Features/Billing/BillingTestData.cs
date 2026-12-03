using FlowLedger.Application.Features.Billing;

namespace FlowLedger.Application.Tests.Features.Billing;

/// <summary>Shared fixtures: a release calendar and a valid Enabled configuration. Dates are fixed; nothing here reads the wall clock.</summary>
internal static class BillingTestData
{
    public static DateTimeOffset D(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    public static readonly ReleaseTrain T2025_1 = new(2025, 1);
    public static readonly ReleaseTrain T2025_2 = new(2025, 2);
    public static readonly ReleaseTrain T2026_1 = new(2026, 1);
    public static readonly ReleaseTrain T2026_2 = new(2026, 2);
    public static readonly ReleaseTrain T2027_1 = new(2027, 1);

    /// <summary>2025.1 Jan 1 2025, 2025.2 Oct 1 2025, 2026.1 Jan 1 2026, 2026.2 Oct 1 2026, 2027.1 Jan 1 2027.</summary>
    public static TrainSchedule Schedule() => new(
    [
        (T2025_1, D(2025, 1, 1)),
        (T2025_2, D(2025, 10, 1)),
        (T2026_1, D(2026, 1, 1)),
        (T2026_2, D(2026, 10, 1)),
        (T2027_1, D(2027, 1, 1)),
    ]);

    public static BillingOptions Enabled(LicenceAccrualMode mode = LicenceAccrualMode.Monthly, bool connectivityIncluded = false) => new()
    {
        Mode = BillingMode.Enabled,
        AppReleaseTrain = "2026.2",
        Trains =
        [
            new() { Train = "2025.1", ReleasedOn = D(2025, 1, 1) },
            new() { Train = "2025.2", ReleasedOn = D(2025, 10, 1) },
            new() { Train = "2026.1", ReleasedOn = D(2026, 1, 1) },
            new() { Train = "2026.2", ReleasedOn = D(2026, 10, 1) },
            new() { Train = "2027.1", ReleasedOn = D(2027, 1, 1) },
        ],
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m, PriceId = "price_test_base" },
        AddOns =
        [
            new() { Id = "plus", Name = "Plus", MonthlyPrice = 10m, PriceId = "price_test_plus" },
            new() { Id = "pro", Name = "Pro", MonthlyPrice = 25m, PriceId = "price_test_pro" },
            new() { Id = "max", Name = "Max", MonthlyPrice = 50m, PriceId = "price_test_max" },
        ],
        Connectivity = new() { MonthlyMinimum = 5m, Included = connectivityIncluded, PriceId = connectivityIncluded ? null : "price_test_connectivity" },
        Stripe = new()
        {
            SecretKey = "sk_test_unit_secret_value",
            WebhookSecret = "whsec_unit_secret_value",
            SuccessUrl = "https://flow.example.test/billing/success",
            CancelUrl = "https://flow.example.test/billing/cancel",
            PortalReturnUrl = "https://flow.example.test/settings",
        },
        Licence = new() { AccrualMode = mode, MonthsPerTrain = 12 },
        ProviderCostPlans = [Quiltt()],
    };

    /// <summary>
    /// <see cref="Enabled"/> plus the grants the demo catalogues in the entitlement tests rely on: the base plan lists the <c>demo.*</c> base features and the
    /// <c>pro</c> add-on lists <c>demo.pro</c>. The demo keys are not in the shipped catalogue, so this is never passed to the validator.
    /// </summary>
    public static BillingOptions EnabledWithDemoGrants(LicenceAccrualMode mode = LicenceAccrualMode.Monthly, bool connectivityIncluded = false)
    {
        var options = Enabled(mode, connectivityIncluded);
        options.BasePlan.Features = ["demo.old", "demo.mid", "demo.new", "demo.base", "demo.next"];
        options.AddOns.Single(a => a.Id == "pro").Features = ["demo.pro"];
        return options;
    }

    public static ProviderCostPlanOptions Quiltt() => new() { Name = "Quiltt", MonthlyBase = 100m, IncludedActiveUsers = 50, PerAdditionalUser = 2m };

    public static PaidPeriod P(DateTimeOffset start, DateTimeOffset end) => new(start, end);

    public static LicenceRecord Licence(IEnumerable<PaidPeriod> periods, bool connectivity = false, params string[] addOns) =>
        new([.. periods], addOns, connectivity);
}
