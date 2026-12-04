using System.Text;
using FlowLedger.Application.Features.Billing;
using Stripe;
using Stripe.Checkout;

namespace FlowLedger.Infrastructure.Billing;

/// <summary>
/// The Stripe adapter behind <see cref="IBillingProvider"/> (ADR 0024). Stripe-hosted Checkout and Customer Portal do the card handling, so no
/// card data ever reaches FlowLedger. Price ids and redirect URLs come from <see cref="BillingOptions"/>; the request never chooses them.
/// The signing secret and API key live only in this object and are never logged or placed in an exception message.
/// </summary>
internal sealed class StripeBillingProvider : IBillingProvider, ISubscriptionCanceller
{
    private readonly StripeBillingOptions _options;
    private readonly BillingCatalogue _catalogue;
    private readonly TimeProvider _clock;
    private readonly StripeClient _client;

    public StripeBillingProvider(BillingOptions options, BillingCatalogue catalogue, TimeProvider clock, StripeClient? client = null)
    {
        _options = options.Stripe;
        _catalogue = catalogue;
        _clock = clock;
        _client = client ?? new StripeClient(options.Stripe.SecretKey);
    }

    public async Task<string> CreateCustomerAsync(string idempotencyKey, CancellationToken ct)
    {
        return await CallAsync(async () =>
            (await _client.V1.Customers.CreateAsync(new CustomerCreateOptions(), new RequestOptions { IdempotencyKey = idempotencyKey }, ct)).Id);
    }

    public async Task<Uri> CreateCheckoutSessionAsync(string customerId, IReadOnlyList<CheckoutLine> lines, CancellationToken ct)
    {
        var options = new Stripe.Checkout.SessionCreateOptions
        {
            Mode = "subscription",
            Customer = customerId,
            SuccessUrl = _options.SuccessUrl,
            CancelUrl = _options.CancelUrl,
            LineItems = [.. lines.Select(l => new SessionLineItemOptions { Price = l.PriceId, Quantity = l.Quantity })],
        };
        if (_options.AutomaticTax)
        {
            // Stripe Tax needs a customer address. Checkout must collect it and, because we pass an existing Customer, be told to save it back
            // (customer_update[address]=auto); otherwise Stripe rejects the session ("requires a valid address on the Customer").
            options.AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true };
            options.BillingAddressCollection = "required";
            options.CustomerUpdate = new SessionCustomerUpdateOptions { Address = "auto" };
        }

        return await CallAsync(async () => new Uri((await _client.V1.Checkout.Sessions.CreateAsync(options, cancellationToken: ct)).Url));
    }

    public async Task<Uri> CreatePortalSessionAsync(string customerId, CancellationToken ct)
    {
        var options = new Stripe.BillingPortal.SessionCreateOptions { Customer = customerId, ReturnUrl = _options.PortalReturnUrl };
        return await CallAsync(async () => new Uri((await _client.V1.BillingPortal.Sessions.CreateAsync(options, cancellationToken: ct)).Url));
    }

    public async Task CancelSubscriptionAsync(string subscriptionId, CancellationToken ct)
    {
        await CallAsync(async () =>
        {
            try
            {
                await _client.V1.Subscriptions.CancelAsync(subscriptionId, options: null, requestOptions: null, cancellationToken: ct);
            }
            catch (StripeException ex) when (ex.StripeError?.Code == "resource_missing")
            {
                // Already gone on the processor side: nothing left to cancel.
            }

            return true;
        });
    }

    /// <summary>Stripe errors can echo request detail; callers get a fixed message and the cause stays on the inner exception for the server log.</summary>
    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (StripeException ex)
        {
            throw new BillingProviderException("The payment processor rejected the request.", ex);
        }
    }

    public BillingWebhookEvent VerifyWebhook(ReadOnlySpan<byte> body, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader) || string.IsNullOrWhiteSpace(_options.WebhookSecret))
        {
            throw new BillingWebhookSignatureException("Missing webhook signature.");
        }

        // Stripe's own check: HMAC-SHA256 over "{t}.{body}" with constant-time comparison, any v1 candidate (secret rotation), and the
        // replay window. The clock is injected so the tolerance is testable.
        bool valid;
        try
        {
            EventUtility.ValidateSignature(
                Encoding.UTF8.GetString(body), signatureHeader, _options.WebhookSecret, _options.WebhookToleranceSeconds, _clock.GetUtcNow().ToUnixTimeSeconds());
            valid = true;
        }
        catch (StripeException)
        {
            valid = false;
        }

        if (!valid)
        {
            throw new BillingWebhookSignatureException("Invalid webhook signature.");
        }

        return StripeEventParser.Parse(body, _catalogue);
    }
}
