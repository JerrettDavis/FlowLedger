namespace FlowLedger.Application.Features.Billing;

/// <summary>Whether billing gates anything. <see cref="Disabled"/> (the default) means every feature is on, so self-hosted installs are unchanged.</summary>
internal enum BillingMode
{
    Disabled = 0,
    Enabled = 1,
}

/// <summary>How paid months turn into covered release trains after a lapse (ADR 0024 open decision).</summary>
internal enum LicenceAccrualMode
{
    /// <summary>Every paid month accrues, across gaps; one extra train per <c>MonthsPerTrain</c> paid months.</summary>
    Monthly = 0,

    /// <summary>Only unbroken paid runs count: each run earns one train per <c>MonthsPerTrain</c> months, and runs never combine.</summary>
    ContinuousYear = 1,
}

/// <summary>
/// The <c>Billing</c> configuration section. Every price, tier and limit is configuration (ADR 0024), never a code constant; the shipped
/// values live in appsettings.json. Validated on start by <see cref="BillingOptionsValidator"/> (strictly only when <see cref="Mode"/> is Enabled).
/// </summary>
internal sealed class BillingOptions
{
    public const string SectionName = "Billing";

    public BillingMode Mode { get; set; }

    /// <summary>The feature train this build ships (<c>2026.1</c>); must appear in <see cref="Trains"/> when billing is enabled.</summary>
    public string? AppReleaseTrain { get; set; }

    /// <summary>The release calendar: when each train shipped. Drives baseline and cap of a lapsed licence.</summary>
    public List<TrainReleaseOptions> Trains { get; set; } = [];

    public PlanOptions BasePlan { get; set; } = new();

    /// <summary>
    /// Sellable packages beyond the base plan (premium, business, ...). Which ambiguous reading each one takes (does it replace the base plan or
    /// stack on it, does it include connectivity or add-ons) is configuration, so the catalogue stays transparent and tweakable (ADR 0024 addendum, #309).
    /// </summary>
    public List<PackageOptions> Packages { get; set; } = [];

    /// <summary>The Stripe account the adapter talks to (ADR 0024 B2). Required only when <see cref="Mode"/> is Enabled; never has a default.</summary>
    public StripeBillingOptions Stripe { get; set; } = new();

    public List<AddOnOptions> AddOns { get; set; } = [];

    public ConnectivityBillingOptions Connectivity { get; set; } = new();

    public LicenceBillingOptions Licence { get; set; } = new();

    public List<ProviderCostPlanOptions> ProviderCostPlans { get; set; } = [];

    /// <summary>A copy of these bound options with <see cref="Mode"/> Enabled: what the startup validator would judge if the operator switched billing on (setup wizard, #297).</summary>
    internal BillingOptions WithModeEnabled()
    {
        var copy = (BillingOptions)MemberwiseClone();
        copy.Mode = BillingMode.Enabled;
        return copy;
    }
}

internal sealed class TrainReleaseOptions
{
    public string? Train { get; set; }

    public DateTimeOffset ReleasedOn { get; set; }
}

internal sealed class PlanOptions
{
    public string? Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    /// <summary>The processor's recurring Price id for this plan (Stripe <c>price_...</c>). Configuration, never a code constant.</summary>
    public string? PriceId { get; set; }

    /// <summary>The feature keys (see <see cref="FeatureCatalogue"/>) a holder of this plan has. Plan membership is configuration, not code.</summary>
    public List<string> Features { get; set; } = [];
}

/// <summary>
/// A sellable bundle priced by its own Stripe Price. <see cref="Standalone"/> says whether it is bought instead of the base plan (true) or on
/// top of it (false: checkout adds the base plan line too). Everything it grants is listed, so nothing is implied by its name.
/// </summary>
internal sealed class PackageOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    /// <summary>The processor's recurring Price id for this package.</summary>
    public string? PriceId { get; set; }

    /// <summary>True: sold without the base plan (it replaces it). False: it extends the base plan, and checkout also bills the base plan.</summary>
    public bool Standalone { get; set; }

    /// <summary>True when holding this package also grants provider connectivity (bank sync), so no connectivity line is needed.</summary>
    public bool IncludesConnectivity { get; set; }

    /// <summary>Feature keys this package grants.</summary>
    public List<string> Features { get; set; } = [];

    /// <summary>Ids of <see cref="BillingOptions.AddOns"/> entries this package includes without a separate charge.</summary>
    public List<string> IncludesAddOns { get; set; } = [];
}

internal sealed class AddOnOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    /// <summary>The processor's recurring Price id for this add-on.</summary>
    public string? PriceId { get; set; }

    /// <summary>Feature keys this add-on grants.</summary>
    public List<string> Features { get; set; } = [];
}

internal sealed class ConnectivityBillingOptions
{
    /// <summary>Minimum monthly charge per connected user while a provider is linked.</summary>
    public decimal MonthlyMinimum { get; set; }

    /// <summary>True when the connectivity charge is part of the base plan price rather than a separate line item.</summary>
    public bool Included { get; set; }

    /// <summary>
    /// True when connectivity can also be bought without the base plan (a standalone connectivity subscription). The Price id below is that SKU, so it is
    /// required whenever this is true or <see cref="Included"/> is false.
    /// </summary>
    public bool Standalone { get; set; }

    /// <summary>The processor's recurring Price id for the connectivity line item; required when <see cref="Included"/> is false or <see cref="Standalone"/> is true.</summary>
    public string? PriceId { get; set; }
}

/// <summary>
/// <c>Billing:Stripe</c>. The secret key and the webhook signing secret are secrets: supply them through user-secrets, environment
/// variables or a secret file, never appsettings.json. All redirect targets are configuration so a request can never choose where Stripe sends the browser.
/// </summary>
internal sealed class StripeBillingOptions
{
    public const int DefaultWebhookToleranceSeconds = 300;

    /// <summary>The API key (<c>sk_test_...</c> in test mode, <c>sk_live_...</c> or a restricted <c>rk_...</c> key in production).</summary>
    public string? SecretKey { get; set; }

    /// <summary>The webhook endpoint signing secret (<c>whsec_...</c>).</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>Where Checkout sends the browser after a successful payment.</summary>
    public string? SuccessUrl { get; set; }

    /// <summary>Where Checkout sends the browser when the user backs out.</summary>
    public string? CancelUrl { get; set; }

    /// <summary>Where the Customer Portal sends the browser when the user is done.</summary>
    public string? PortalReturnUrl { get; set; }

    /// <summary>How far a webhook timestamp may be from now before the delivery is refused as a replay.</summary>
    public int WebhookToleranceSeconds { get; set; } = DefaultWebhookToleranceSeconds;

    /// <summary>
    /// Turns on Stripe Tax for Checkout (<c>automatic_tax</c>). Off by default. When on, Checkout also collects the billing address and saves it to the
    /// existing customer so tax can be computed. Needs a Stripe Tax registration and origin address in the Stripe account (operator item).
    /// </summary>
    public bool AutomaticTax { get; set; }

    /// <summary>Hides both secrets so an options dump or a stray <c>ToString</c> in a log line cannot leak them.</summary>
    public override string ToString() => "StripeBillingOptions { secrets redacted }";
}

internal sealed class LicenceBillingOptions
{
    public LicenceAccrualMode AccrualMode { get; set; }

    /// <summary>Paid months that earn one extra covered train.</summary>
    public int MonthsPerTrain { get; set; }
}

/// <summary>What a data provider costs us: <c>MonthlyBase</c> covers <c>IncludedActiveUsers</c>, each further active user costs <c>PerAdditionalUser</c>.</summary>
internal sealed class ProviderCostPlanOptions
{
    public string? Name { get; set; }

    public decimal MonthlyBase { get; set; }

    public int IncludedActiveUsers { get; set; }

    public decimal PerAdditionalUser { get; set; }

    /// <summary>
    /// Percent of <see cref="IncludedActiveUsers"/> at which the margin report flags the provider as nearing its included users
    /// (<c>capacityStatus: near</c>); 0 turns the flag off. Report-only: nothing is gated or billed on it.
    /// </summary>
    public int CapacityAlertPercent { get; set; } = 80;
}
