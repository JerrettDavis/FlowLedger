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
}

internal sealed class AddOnOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    /// <summary>The processor's recurring Price id for this add-on.</summary>
    public string? PriceId { get; set; }
}

internal sealed class ConnectivityBillingOptions
{
    /// <summary>Minimum monthly charge per connected user while a provider is linked.</summary>
    public decimal MonthlyMinimum { get; set; }

    /// <summary>True when the connectivity charge is part of the base plan price rather than a separate line item.</summary>
    public bool Included { get; set; }

    /// <summary>The processor's recurring Price id for the connectivity line item; required when <see cref="Included"/> is false.</summary>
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
}
