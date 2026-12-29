namespace FlowLedger.Application.Features.HomeAssistant;

/// <summary>Event kinds FlowLedger can send to Home Assistant. The wire value is the snake_case string.</summary>
public static class HaEventKinds
{
    public const string BillDueSoon = "bill_due_soon";
    public const string BillPaid = "bill_paid";
    public const string PaycheckExpected = "paycheck_expected";
    public const string PaycheckReceived = "paycheck_received";
    public const string Overdraft = "overdraft";
    public const string LowBalanceForecast = "low_balance_forecast";
    public const string BudgetAlert = "budget_alert";
    public const string LargeCharge = "large_charge";
    public const string PriceIncrease = "price_increase";
    public const string NewSubscription = "new_subscription";
    public const string LowBalance = "low_balance";
    public const string GoalSlipping = "goal_slipping";

    /// <summary>A bank connection (e.g. SimpleFIN Bridge) needs the household to reconnect or re-authenticate it.</summary>
    public const string ConnectionAttention = "connection_attention";

    public static IReadOnlyList<string> All { get; } =
        [BillDueSoon, BillPaid, PaycheckExpected, PaycheckReceived, Overdraft, LowBalanceForecast, BudgetAlert,
         LargeCharge, PriceIncrease, NewSubscription, LowBalance, GoalSlipping, ConnectionAttention];
}

/// <summary>
/// Per-household Home Assistant sharing settings. The webhook URL is a secret and is never part of this read model:
/// <see cref="HasWebhook"/> says whether one is stored and <see cref="WebhookHost"/> shows only its host.
/// </summary>
public sealed record HomeAssistantSettings(
    bool Enabled,
    bool HasWebhook,
    string? WebhookHost,
    bool ShareAmounts,
    bool IncludeNames,
    int LeadDays,
    IReadOnlyList<string> Kinds,
    DateTimeOffset? LastSentUtc,
    string? LastError)
{
    public const int DefaultLeadDays = 3;

    public static HomeAssistantSettings Default { get; } =
        new(false, false, null, false, true, DefaultLeadDays, HaEventKinds.All, null, null);
}

/// <summary>An event ready to send. Amount/Balance are only ever populated when the household opted in to sharing numbers.</summary>
public sealed record HaEvent(
    string Kind,
    string Severity,
    string Title,
    string Message,
    string DedupeKey,
    string? Subject = null,
    DateOnly? Date = null,
    int? DueInDays = null,
    decimal? Amount = null,
    decimal? Balance = null);

/// <summary>Inputs to the pure detector (no I/O).</summary>
internal sealed record HaFlow(Guid Id, string Name, string? Counterparty, bool IsIncome, decimal Amount, IReadOnlyList<DateOnly> Dates);

internal sealed record HaAccountBalance(Guid Id, string Name, decimal Balance, bool IsLiquid);

internal sealed record HaRecentTransaction(string Description, string? Merchant, bool IsIncome, decimal Amount, DateOnly Date);

internal sealed record HaBudgetBreach(string Category, bool Over);

/// <summary>A provider connection the household has to reconnect (or that keeps failing). <paramref name="Connector"/> is the provider id, e.g. <c>simplefin</c>.</summary>
internal sealed record HaConnectionIssue(string Connector, string Institution, DateTimeOffset At);

/// <summary>Where alert events come from: the detection Home Assistant already uses, also delivered to subscribed webhooks.</summary>
public interface IAlertEventSource
{
    /// <summary>The date events are keyed by (server-local), so every delivery path shares dedupe keys.</summary>
    DateOnly Today { get; }

    /// <summary>The events raised now under <paramref name="settings"/> (which kinds, and whether amounts and names are shared).</summary>
    Task<IReadOnlyList<HaEvent>> DetectAsync(DateOnly today, HomeAssistantSettings settings, CancellationToken ct = default);
}
