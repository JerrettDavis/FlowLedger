using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FlowLedger.Application.Features.Billing;

namespace FlowLedger.Infrastructure.Tests.Billing;

/// <summary>Signed Stripe payload fixtures. Nothing here talks to Stripe: signatures are computed with the documented scheme (<c>t=,v1=HMAC-SHA256("{t}.{body}")</c>).</summary>
internal static class StripeFixtures
{
    public const string WebhookSecret = "whsec_fixture_signing_secret";
    public const string SecretKey = "sk_test_fixture_api_key";

    public static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    public static BillingOptions Options() => new()
    {
        Mode = BillingMode.Enabled,
        AppReleaseTrain = "2026.2",
        Trains =
        [
            new() { Train = "2025.1", ReleasedOn = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            new() { Train = "2025.2", ReleasedOn = new(2025, 10, 1, 0, 0, 0, TimeSpan.Zero) },
            new() { Train = "2026.1", ReleasedOn = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            new() { Train = "2026.2", ReleasedOn = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero) },
        ],
        BasePlan = new() { Name = "Base", MonthlyPrice = 5m, PriceId = "price_base" },
        AddOns = [new() { Id = "plus", Name = "Plus", MonthlyPrice = 10m, PriceId = "price_plus" }],
        Packages = [new() { Id = "premium", Name = "Premium", MonthlyPrice = 8m, PriceId = "price_premium", Standalone = true, IncludesConnectivity = true }],
        Connectivity = new() { MonthlyMinimum = 5m, Included = false, PriceId = "price_conn" },
        Licence = new() { AccrualMode = LicenceAccrualMode.Monthly, MonthsPerTrain = 12 },
        Stripe = new()
        {
            SecretKey = SecretKey,
            WebhookSecret = WebhookSecret,
            SuccessUrl = "https://flow.example.test/ok",
            CancelUrl = "https://flow.example.test/cancel",
            PortalReturnUrl = "https://flow.example.test/settings",
        },
    };

    public static string Sign(string body, DateTimeOffset at, string secret = WebhookSecret)
    {
        var t = at.ToUnixTimeSeconds();
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"));
        return $"t={t},v1={Convert.ToHexStringLower(mac)}";
    }

    private static long Unix(DateTimeOffset at) => at.ToUnixTimeSeconds();

    private static string Envelope(string id, string type, DateTimeOffset created, JsonObject obj) =>
        new JsonObject
        {
            ["id"] = id,
            ["object"] = "event",
            ["type"] = type,
            ["created"] = Unix(created),
            ["data"] = new JsonObject { ["object"] = obj },
        }.ToJsonString();

    private static JsonObject Period(DateTimeOffset start, DateTimeOffset end) => new() { ["start"] = Unix(start), ["end"] = Unix(end) };

    public static string CheckoutCompleted(string id, string customer, string subscription, DateTimeOffset created, string? metadataTenant = null) =>
        Envelope(id, "checkout.session.completed", created, new JsonObject
        {
            ["id"] = "cs_test_1",
            ["customer"] = customer,
            ["subscription"] = subscription,
            ["client_reference_id"] = metadataTenant,
            ["metadata"] = new JsonObject { ["tenant"] = metadataTenant },
        });

    /// <summary>A subscription whose period sits on the item (Stripe API 2025-03-31 and later).</summary>
    public static string SubscriptionUpdated(
        string id, string customer, string subscription, string status, DateTimeOffset created, DateTimeOffset periodStart, DateTimeOffset periodEnd,
        string type = "customer.subscription.updated", DateTimeOffset? endedAt = null, params string[] prices) =>
        Envelope(id, type, created, new JsonObject
        {
            ["id"] = subscription,
            ["customer"] = customer,
            ["status"] = status,
            ["ended_at"] = endedAt is { } e ? Unix(e) : null,
            ["items"] = new JsonObject
            {
                ["data"] = new JsonArray([.. prices.Select(p => (JsonNode)new JsonObject
                {
                    ["price"] = new JsonObject { ["id"] = p },
                    ["current_period_start"] = Unix(periodStart),
                    ["current_period_end"] = Unix(periodEnd),
                })]),
            },
        });

    /// <summary>A subscription with the period on the subscription itself (older API versions).</summary>
    public static string SubscriptionLegacyPeriod(string id, string customer, string subscription, DateTimeOffset created, DateTimeOffset periodStart, DateTimeOffset periodEnd) =>
        Envelope(id, "customer.subscription.created", created, new JsonObject
        {
            ["id"] = subscription,
            ["customer"] = customer,
            ["status"] = "active",
            ["current_period_start"] = Unix(periodStart),
            ["current_period_end"] = Unix(periodEnd),
            ["items"] = new JsonObject { ["data"] = new JsonArray(new JsonObject { ["price"] = new JsonObject { ["id"] = "price_base" } }) },
        });

    /// <summary>An invoice in the current API shape: the subscription under <c>parent</c>, the price under <c>pricing</c>.</summary>
    public static string InvoicePaid(string id, string customer, string subscription, DateTimeOffset created, DateTimeOffset periodStart, DateTimeOffset periodEnd, string type = "invoice.paid") =>
        Envelope(id, type, created, new JsonObject
        {
            ["id"] = "in_1",
            ["customer"] = customer,
            ["parent"] = new JsonObject { ["subscription_details"] = new JsonObject { ["subscription"] = subscription } },
            ["lines"] = new JsonObject
            {
                ["data"] = new JsonArray(new JsonObject
                {
                    ["period"] = Period(periodStart, periodEnd),
                    ["pricing"] = new JsonObject { ["price_details"] = new JsonObject { ["price"] = "price_base" } },
                }),
            },
        });

    /// <summary>An invoice in the legacy shape: <c>subscription</c> at the top, <c>price.id</c> on the line, plus a proration line that must not count.</summary>
    public static string InvoicePaidLegacy(string id, string customer, string subscription, DateTimeOffset created, DateTimeOffset periodStart, DateTimeOffset periodEnd) =>
        Envelope(id, "invoice.paid", created, new JsonObject
        {
            ["id"] = "in_2",
            ["customer"] = customer,
            ["subscription"] = subscription,
            ["lines"] = new JsonObject
            {
                ["data"] = new JsonArray(
                    new JsonObject { ["period"] = Period(periodStart, periodEnd), ["price"] = new JsonObject { ["id"] = "price_base" } },
                    new JsonObject { ["proration"] = true, ["period"] = Period(periodStart.AddDays(3), periodEnd.AddYears(5)), ["price"] = new JsonObject { ["id"] = "price_plus" } }),
            },
        });

    public static BillingWebhookEvent Event(
        string id, BillingEventKind kind, string customer, string? subscription, DateTimeOffset created,
        DateTimeOffset? start = null, DateTimeOffset? end = null, string? status = null, DateTimeOffset? endedAt = null,
        IReadOnlyList<string>? addOns = null, bool connectivity = false, bool basePlan = true, IReadOnlyList<string>? packages = null) =>
        new(id, kind.ToString(), kind, created, customer, subscription, status, start, end, endedAt, addOns ?? [], connectivity, basePlan)
        {
            PackageIds = packages ?? [],
        };
}
