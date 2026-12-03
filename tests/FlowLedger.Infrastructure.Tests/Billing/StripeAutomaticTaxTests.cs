using System.Net;
using System.Text;
using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.Billing;
using FlowLedger.TestSupport;
using FluentAssertions;
using Stripe;
using static FlowLedger.Infrastructure.Tests.Billing.StripeFixtures;

namespace FlowLedger.Infrastructure.Tests.Billing;

/// <summary>
/// #309: <c>Billing:Stripe:AutomaticTax</c> reaches Checkout session creation. With an existing Customer Stripe Tax needs an address, so the
/// session must collect the billing address and save it back to the customer (customer_update[address]=auto). No network: a stub handler records the form body.
/// </summary>
public sealed class StripeAutomaticTaxTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"cs_test_1","object":"checkout.session","url":"https://checkout.stripe.test/c/pay/cs_test_1"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static async Task<string> CheckoutFormAsync(bool automaticTax)
    {
        var options = Options();
        options.Stripe.AutomaticTax = automaticTax;
        var handler = new RecordingHandler();
        var client = new StripeClient(new StripeClientOptions { ApiKey = SecretKey, HttpClient = new SystemNetHttpClient(new HttpClient(handler)) });
        var provider = new StripeBillingProvider(options, new BillingCatalogue(options), TestClock.At(Now), client);

        var url = await provider.CreateCheckoutSessionAsync("cus_1", [new CheckoutLine("price_base", 1)], default);

        url.Host.Should().Be("checkout.stripe.test");
        return Uri.UnescapeDataString(handler.Body!);
    }

    [Fact]
    public async Task Automatic_tax_off_sends_none_of_the_tax_parameters()
    {
        var form = await CheckoutFormAsync(automaticTax: false);

        form.Should().Contain("customer=cus_1");
        form.Should().NotContain("automatic_tax").And.NotContain("customer_update").And.NotContain("billing_address_collection");
    }

    [Fact]
    public async Task Automatic_tax_on_enables_stripe_tax_and_saves_the_collected_address_to_the_existing_customer()
    {
        var form = await CheckoutFormAsync(automaticTax: true);

        form.Should().Contain("automatic_tax[enabled]=true");
        form.Should().Contain("customer_update[address]=auto");
        form.Should().Contain("billing_address_collection=required");
    }

    [Fact]
    public void Automatic_tax_is_off_by_default()
    {
        new StripeBillingOptions().AutomaticTax.Should().BeFalse();
    }
}
