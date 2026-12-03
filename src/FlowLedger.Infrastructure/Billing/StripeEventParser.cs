using System.Text.Json;
using FlowLedger.Application.Features.Billing;

namespace FlowLedger.Infrastructure.Billing;

/// <summary>
/// Normalises an already signature-verified Stripe event body into a <see cref="BillingWebhookEvent"/>. Reads the JSON directly rather than
/// through Stripe.net's typed models so the field moves between Stripe API versions (subscription period on the item vs the
/// subscription, invoice subscription under <c>parent</c> vs top level, line price under <c>pricing</c> vs <c>price</c>) do not matter.
/// Metadata and client reference ids are deliberately never read: only the customer id identifies a tenant.
/// </summary>
internal static class StripeEventParser
{
    public static BillingWebhookEvent Parse(ReadOnlySpan<byte> body, BillingCatalogue catalogue)
    {
        try
        {
            using var document = JsonDocument.Parse(body.ToArray());
            var root = document.RootElement;
            var id = Str(root, "id") ?? throw new BillingWebhookPayloadException("The event has no id.");
            var type = Str(root, "type") ?? throw new BillingWebhookPayloadException("The event has no type.");
            var created = Time(root, "created") ?? throw new BillingWebhookPayloadException("The event has no created time.");
            var obj = root.TryGetProperty("data", out var data) && data.TryGetProperty("object", out var o) && o.ValueKind == JsonValueKind.Object ? o : default;

            return type switch
            {
                "checkout.session.completed" => Checkout(id, type, created, obj),
                "customer.subscription.created" or "customer.subscription.updated" => Subscription(id, type, created, obj, BillingEventKind.SubscriptionChanged, catalogue),
                "customer.subscription.deleted" => Subscription(id, type, created, obj, BillingEventKind.SubscriptionDeleted, catalogue),
                "invoice.paid" => Invoice(id, type, created, obj, BillingEventKind.InvoicePaid, catalogue),
                "invoice.payment_failed" => Invoice(id, type, created, obj, BillingEventKind.InvoicePaymentFailed, catalogue),
                _ => new BillingWebhookEvent(id, type, BillingEventKind.Other, created, null, null, null, null, null, null, [], false, false),
            };
        }
        catch (JsonException ex)
        {
            throw new BillingWebhookPayloadException("The event body is not valid JSON.", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or FormatException)
        {
            throw new BillingWebhookPayloadException("The event body has an unexpected shape.", ex);
        }
    }

    private static BillingWebhookEvent Checkout(string id, string type, DateTimeOffset created, JsonElement obj) =>
        new(id, type, BillingEventKind.CheckoutCompleted, created, Ref(obj, "customer"), Ref(obj, "subscription"), null, null, null, null, [], false, false);

    private static BillingWebhookEvent Subscription(
        string id, string type, DateTimeOffset created, JsonElement obj, BillingEventKind kind, BillingCatalogue catalogue)
    {
        var prices = new List<string>();
        var starts = new List<DateTimeOffset>();
        var ends = new List<DateTimeOffset>();
        foreach (var item in Items(obj, "items"))
        {
            if (item.TryGetProperty("price", out var price) && Str(price, "id") is { } priceId)
            {
                prices.Add(priceId);
            }

            AddIfPresent(starts, Time(item, "current_period_start"));
            AddIfPresent(ends, Time(item, "current_period_end"));
        }

        var periodStart = Time(obj, "current_period_start") ?? (starts.Count > 0 ? starts.Min() : null);
        var periodEnd = Time(obj, "current_period_end") ?? (ends.Count > 0 ? ends.Max() : null);
        var classified = catalogue.Classify(prices);
        return new BillingWebhookEvent(
            id, type, kind, created, Ref(obj, "customer"), Str(obj, "id"), Str(obj, "status"),
            periodStart, periodEnd, Time(obj, "ended_at") ?? Time(obj, "canceled_at"),
            classified.AddOnIds, classified.HasConnectivity, classified.HasBasePlan)
        {
            PackageIds = classified.PackageIds,
        };
    }

    private static BillingWebhookEvent Invoice(
        string id, string type, DateTimeOffset created, JsonElement obj, BillingEventKind kind, BillingCatalogue catalogue)
    {
        var subscription = Ref(obj, "subscription")
            ?? (obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object
                && parent.TryGetProperty("subscription_details", out var details) && details.ValueKind == JsonValueKind.Object
                    ? Ref(details, "subscription")
                    : null);

        var prices = new List<string>();
        var starts = new List<DateTimeOffset>();
        var ends = new List<DateTimeOffset>();
        foreach (var line in Items(obj, "lines"))
        {
            if (IsProration(line))
            {
                continue;   // a mid-cycle change line carries a partial period: it is a charge, not the billed service period
            }

            if (line.TryGetProperty("period", out var period) && period.ValueKind == JsonValueKind.Object
                && Time(period, "start") is { } start && Time(period, "end") is { } end && end > start)
            {
                starts.Add(start);
                ends.Add(end);
            }

            if (LinePrice(line) is { } priceId)
            {
                prices.Add(priceId);
            }
        }

        var classified = catalogue.Classify(prices);
        return new BillingWebhookEvent(
            id, type, kind, created, Ref(obj, "customer"), subscription, null,
            starts.Count > 0 ? starts.Min() : null, ends.Count > 0 ? ends.Max() : null, null,
            classified.AddOnIds, classified.HasConnectivity, classified.HasBasePlan)
        {
            PackageIds = classified.PackageIds,
        };
    }

    private static string? LinePrice(JsonElement line)
    {
        if (line.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object
            && pricing.TryGetProperty("price_details", out var details) && details.ValueKind == JsonValueKind.Object
            && Str(details, "price") is { } current)
        {
            return current;
        }

        return line.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Object ? Str(price, "id") : null;
    }

    private static bool IsProration(JsonElement line)
    {
        if (line.TryGetProperty("proration", out var legacy) && legacy.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return line.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty("subscription_item_details", out var item) && item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("proration", out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    private static IEnumerable<JsonElement> Items(JsonElement obj, string list) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(list, out var container) && container.ValueKind == JsonValueKind.Object
            && container.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
                : [];

    private static void AddIfPresent(List<DateTimeOffset> list, DateTimeOffset? value)
    {
        if (value is { } v)
        {
            list.Add(v);
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A Stripe reference: either the id string, or (expanded) an object with an <c>id</c>.</summary>
    private static string? Ref(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => Str(value, "id"),
            _ => null,
        };
    }

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}
