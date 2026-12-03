using System.Net;
using FlowLedger.Web.ApiClient;

namespace FlowLedger.Web.Shared;

/// <summary>
/// The Web side of ADR 0024's switch. Billing UI shows only when the Web host's <c>Billing:Mode</c> is Enabled (set it on the Api as well);
/// with the default (Disabled) the nav entry is absent and nothing here calls the API.
/// </summary>
public static class BillingUi
{
    public const string ConfigKey = "Billing:Mode";

    /// <summary>The page route, relative to the app base.</summary>
    public const string SubscriptionPath = "account/subscription";

    public static bool IsEnabled(IConfiguration? config) =>
        string.Equals(config?[ConfigKey], "Enabled", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the API refused a call with 402: the account needs an active subscription for that action (for example linking a bank).</summary>
    public static bool IsSubscriptionRequired(Exception ex) => ex is ApiClientException { StatusCode: HttpStatusCode.PaymentRequired };

    /// <summary>The message shown when a 402 stopped a bank link or reconnect.</summary>
    public const string SubscriptionRequiredMessage =
        "Linking a bank needs an active subscription. Your existing data is untouched. Open Subscription to subscribe or add connectivity.";

    /// <summary>A hosted billing address is only followed when it is an absolute https URL.</summary>
    public static bool IsSafeRedirect(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
