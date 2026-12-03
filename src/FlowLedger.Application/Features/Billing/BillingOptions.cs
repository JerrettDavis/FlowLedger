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

    public List<AddOnOptions> AddOns { get; set; } = [];

    public ConnectivityBillingOptions Connectivity { get; set; } = new();

    public LicenceBillingOptions Licence { get; set; } = new();

    public List<ProviderCostPlanOptions> ProviderCostPlans { get; set; } = [];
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
}

internal sealed class AddOnOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public decimal MonthlyPrice { get; set; }
}

internal sealed class ConnectivityBillingOptions
{
    /// <summary>Minimum monthly charge per connected user while a provider is linked.</summary>
    public decimal MonthlyMinimum { get; set; }

    /// <summary>True when the connectivity charge is part of the base plan price rather than a separate line item.</summary>
    public bool Included { get; set; }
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
