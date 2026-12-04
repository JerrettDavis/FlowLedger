namespace FlowLedger.Application.Features.Billing;

/// <summary>One line of a Checkout session: a processor Price id (from configuration) and how many.</summary>
internal sealed record CheckoutLine(string PriceId, long Quantity);

/// <summary>What a verified processor webhook means to FlowLedger, independent of the processor that sent it.</summary>
internal enum BillingEventKind
{
    /// <summary>Not one of the events FlowLedger acts on; acknowledged and dropped.</summary>
    Other = 0,
    CheckoutCompleted,
    SubscriptionChanged,
    SubscriptionDeleted,
    InvoicePaid,
    InvoicePaymentFailed,
}

/// <summary>
/// A verified, normalised webhook event. <see cref="CustomerId"/> is the only thing that ever identifies a tenant (it is looked up in the
/// customer mapping); nothing the payer or the payload metadata claims is carried here. <see cref="PeriodStart"/> / <see cref="PeriodEnd"/>
/// are the paid interval for <see cref="BillingEventKind.InvoicePaid"/> and the current period for subscription events.
/// </summary>
internal sealed record BillingWebhookEvent(
    string EventId,
    string Type,
    BillingEventKind Kind,
    DateTimeOffset Created,
    string? CustomerId,
    string? SubscriptionId,
    string? Status,
    DateTimeOffset? PeriodStart,
    DateTimeOffset? PeriodEnd,
    DateTimeOffset? EndedAt,
    IReadOnlyList<string> AddOnIds,
    bool HasConnectivity,
    bool HasBasePlan)
{
    /// <summary>The configured package ids on the subscription or invoice.</summary>
    public IReadOnlyList<string> PackageIds { get; init; } = [];
}

/// <summary>The signature is missing, malformed, wrong, or older or newer than the replay tolerance. Carries no payload or secret.</summary>
internal sealed class BillingWebhookSignatureException(string message) : Exception(message);

/// <summary>The signature checked out but the body is not an event FlowLedger can read.</summary>
internal sealed class BillingWebhookPayloadException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The processor refused or failed a call (network, auth, bad Price id). Carries a safe message only; the cause is the inner exception.</summary>
internal sealed class BillingProviderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The caller's tenant is not in the tenant directory yet (run the directory population), so billing cannot be attached to it.</summary>
internal sealed class BillingTenantUnknownException() : Exception("This tenant is not in the tenant directory, so it cannot be billed yet.");

/// <summary>
/// The payment processor (ADR 0024: Stripe today; a merchant-of-record is an adapter swap). Everything price-related is passed in from
/// configuration. No method here reads a tenant: the caller supplies the processor customer id it has mapped.
/// </summary>
internal interface IBillingProvider
{
    /// <summary>Creates a processor customer. <paramref name="idempotencyKey"/> makes a retry or a race return the same customer.</summary>
    Task<string> CreateCustomerAsync(string idempotencyKey, CancellationToken ct);

    /// <summary>A hosted Checkout page for a subscription made of <paramref name="lines"/>; returns the URL to redirect the browser to.</summary>
    Task<Uri> CreateCheckoutSessionAsync(string customerId, IReadOnlyList<CheckoutLine> lines, CancellationToken ct);

    /// <summary>A hosted customer-portal page (manage payment method, change or cancel the subscription).</summary>
    Task<Uri> CreatePortalSessionAsync(string customerId, CancellationToken ct);

    /// <summary>Verifies the signature over the exact <paramref name="body"/> bytes and the replay window, then normalises the event.</summary>
    /// <exception cref="BillingWebhookSignatureException">Not authentic or outside the replay tolerance.</exception>
    /// <exception cref="BillingWebhookPayloadException">Authentic but unreadable.</exception>
    BillingWebhookEvent VerifyWebhook(ReadOnlySpan<byte> body, string? signatureHeader);
}

/// <summary>
/// Optional processor capability used by account deletion (#316): cancel a subscription immediately. A separate interface (not a member of
/// <see cref="IBillingProvider"/>) so the checkout/portal/webhook surface and its fakes are untouched.
/// </summary>
internal interface ISubscriptionCanceller
{
    /// <exception cref="BillingProviderException">The processor refused or failed the call.</exception>
    Task CancelSubscriptionAsync(string subscriptionId, CancellationToken ct);
}
