namespace FlowLedger.Web.ApiClient;

/// <summary>The base plan from <c>GET /api/billing/status</c>; <c>Held</c> is true while the subscription is active.</summary>
public sealed record BillingPlanDto(string Name, decimal MonthlyPrice, bool Held);

/// <summary>An add-on from the catalogue; <c>Held</c> is true while it is on the licence.</summary>
public sealed record BillingAddOnDto(string Id, string Name, decimal MonthlyPrice, bool Held);

/// <summary>Provider connectivity: <c>SyncAllowed</c> is what the sync gate answers, <c>Reason</c> says why not.</summary>
public sealed record BillingConnectivityDto(bool Included, bool Paid, decimal MonthlyMinimum, bool SyncAllowed, string? Reason);

/// <summary>One gated feature and whether this account may use it; <c>Access</c> is <c>free</c>, <c>basePlan</c> or <c>addOn</c>.</summary>
public sealed record BillingFeatureDto(
    string Key, string Name, string IntroducedInTrain, string Access, string? AddOnId, bool Allowed, string? Reason);

/// <summary>Lapse details; there is no grace period, the covered release train is what a lapsed licence keeps.</summary>
public sealed record BillingLapseDto(bool Lapsed, DateTimeOffset? LapsedOn, string DataNote);

/// <summary>
/// The signed-in account's subscription (<c>GET /api/billing/status</c>). <c>State</c> is <c>never</c>, <c>active</c> or <c>lapsed</c>.
/// Carries no processor ids or secrets.
/// </summary>
public sealed record SubscriptionStatusDto(
    string State,
    BillingPlanDto Plan,
    IReadOnlyList<BillingAddOnDto> AddOns,
    BillingConnectivityDto Connectivity,
    DateTimeOffset? PaidThrough,
    string AppReleaseTrain,
    string? CoveredTrain,
    string CoverageNote,
    IReadOnlyList<BillingFeatureDto> Features,
    BillingLapseDto Lapse);

/// <summary>The body of <c>POST /api/billing/checkout</c>.</summary>
public sealed record BillingCheckoutRequestDto(IReadOnlyList<string> AddOns, bool IncludeConnectivity);

/// <summary>A hosted-page address returned by checkout or portal; the browser is sent there.</summary>
public sealed record BillingRedirectDto(string Url);

/// <summary>One provider's line in a month of the operator margin report.</summary>
public sealed record BillingProviderMarginDto(
    string Provider, int ActiveUsers, bool PlanConfigured, string? PlanName, decimal ProviderCost, int? BreakEvenActiveUsers, int? IncludedActiveUsers = null, string? CapacityStatus = null);

/// <summary>One month of <c>GET /api/billing/margin</c> (household operator only).</summary>
public sealed record BillingMonthlyMarginDto(
    string Month, int PayingTenants, int ActiveUsers, decimal Revenue, decimal ProviderCost, decimal Margin, decimal? MarginRatio,
    IReadOnlyList<BillingProviderMarginDto> Providers);

/// <summary>The operator margin report, oldest month first.</summary>
public sealed record BillingMarginReportDto(DateTimeOffset GeneratedAt, IReadOnlyList<BillingMonthlyMarginDto> Months);
