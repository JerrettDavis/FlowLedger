using System.Net;
using System.Text;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Setup;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Setup;

/// <summary>The Stripe provisioning client (#338) against a stubbed HttpClient: owned lookup handles, form encoding, the key only in the header, no response body in any error.</summary>
public sealed class StripeProvisioningClientTests
{
    private const string Key = "sk_test_FAKE_not_a_real_key_0001";

    private sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? string.Empty : Uri.UnescapeDataString(await request.Content.ReadAsStringAsync(ct)).Replace('+', ' ');
            Calls.Add((request, body));
            return reply(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (StripeProvisioningClient Client, Stub Stub) Build(Func<HttpRequestMessage, string, HttpResponseMessage> reply)
    {
        var stub = new Stub(reply);
        return (new StripeProvisioningClient(new HttpClient(stub) { BaseAddress = new Uri("https://stripe.example.test/") }), stub);
    }

    [Fact]
    public async Task A_price_is_found_by_lookup_key_and_the_key_travels_only_in_the_header()
    {
        var (client, stub) = Build((_, _) => Json("""{"data":[{"id":"price_1","product":"prod_1","unit_amount":500,"currency":"usd","active":true,"type":"recurring","recurring":{"interval":"month"}}]}"""));

        var price = await client.FindPriceAsync(Key, "flowledger_base_monthly", default);

        price.Should().Be(new StripePriceRef("price_1", "prod_1", 500, "usd", true, true, "month"));
        var (request, _) = stub.Calls.Single();
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.ToString().Should().Contain("lookup_keys[]=flowledger_base_monthly").And.NotContain(Key);
        request.Headers.Authorization!.Parameter.Should().Be(Key);
    }

    [Fact]
    public async Task No_price_with_the_lookup_key_is_null()
    {
        var (client, _) = Build((_, _) => Json("""{"data":[]}"""));

        (await client.FindPriceAsync(Key, "x", default)).Should().BeNull();
    }

    [Fact]
    public async Task Creating_a_price_posts_a_monthly_recurring_price_with_the_lookup_key_and_optional_transfer()
    {
        var (client, stub) = Build((_, _) => Json("""{"id":"price_2","product":"prod_1","unit_amount":1050,"currency":"usd","active":true,"type":"recurring","recurring":{"interval":"month"}}"""));

        await client.CreatePriceAsync(Key, "prod_1", "flowledger_package_business_monthly", "package_business", 1050, "usd", true, default);

        var (request, body) = stub.Calls.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.AbsolutePath.Should().EndWith("v1/prices");
        body.Should().Contain("unit_amount=1050").And.Contain("recurring[interval]=month").And.Contain("lookup_key=flowledger_package_business_monthly")
            .And.Contain("transfer_lookup_key=true").And.Contain("metadata[flowledger_catalogue_id]=package_business");
    }

    [Fact]
    public async Task A_product_is_found_by_its_catalogue_metadata_across_pages()
    {
        var page = 0;
        var (client, stub) = Build((_, _) => ++page == 1
            ? Json("""{"data":[{"id":"prod_a","name":"A","metadata":{}}],"has_more":true}""")
            : Json("""{"data":[{"id":"prod_b","name":"Tax","metadata":{"flowledger_catalogue_id":"addon_tax"}}],"has_more":false}"""));

        var product = await client.FindProductAsync(Key, "addon_tax", default);

        product.Should().Be(new StripeProductRef("prod_b", "Tax"));
        stub.Calls[1].Request.RequestUri!.Query.Should().Contain("starting_after=prod_a");
    }

    [Fact]
    public async Task Creating_a_webhook_returns_the_secret_and_never_puts_it_in_the_text_of_the_result()
    {
        var (client, stub) = Build((_, _) => Json("""{"id":"we_1","secret":"whsec_FAKE_abc","url":"https://flow.example.test/api/billing/stripe/webhook"}"""));

        var created = await client.CreateWebhookAsync(Key, "https://flow.example.test/api/billing/stripe/webhook", ["invoice.paid", "invoice.payment_failed"], default);

        created.Secret.Should().Be("whsec_FAKE_abc");
        created.ToString().Should().NotContain("whsec_");
        stub.Calls.Single().Body.Should().Contain("enabled_events[]=invoice.paid").And.Contain("enabled_events[]=invoice.payment_failed");
    }

    [Fact]
    public async Task A_webhook_response_without_a_secret_is_an_actionable_error()
    {
        var (client, _) = Build((_, _) => Json("""{"id":"we_1"}"""));

        var act = () => client.CreateWebhookAsync(Key, "https://flow.example.test/hook", ["invoice.paid"], default);

        (await act.Should().ThrowAsync<SetupProbeException>()).WithMessage("*did not return its signing secret*");
    }

    [Fact]
    public async Task A_webhook_is_found_by_url_with_its_events()
    {
        var (client, _) = Build((_, _) => Json("""{"data":[{"id":"we_9","url":"https://other.example.test/x","enabled_events":["*"],"status":"enabled"},{"id":"we_1","url":"https://flow.example.test/hook","enabled_events":["invoice.paid"],"status":"enabled"}],"has_more":false}"""));

        var hook = await client.FindWebhookAsync(Key, "https://flow.example.test/hook", default);

        hook!.Id.Should().Be("we_1");
        hook.Events.Should().Equal("invoice.paid");
    }

    [Fact]
    public async Task The_portal_configuration_is_found_by_metadata_and_created_with_cancel_and_payment_settings()
    {
        var (client, stub) = Build((request, _) => request.Method == HttpMethod.Get
            ? Json("""{"data":[{"id":"bpc_1","default_return_url":"https://flow.example.test/settings","metadata":{"flowledger_managed":"true"}}],"has_more":false}""")
            : Json("""{"id":"bpc_2"}"""));

        (await client.FindPortalAsync(Key, default))!.Id.Should().Be("bpc_1");
        await client.UpsertPortalAsync(Key, null, "https://flow.example.test/settings", default);

        stub.Calls[1].Body.Should().Contain("default_return_url=https://flow.example.test/settings").And.Contain("features[subscription_cancel][mode]=at_period_end")
            .And.Contain("features[payment_method_update][enabled]=true").And.Contain("metadata[flowledger_managed]=true");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "rejected the key")]
    [InlineData(HttpStatusCode.Forbidden, "restricted key needs write access")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate limiting")]
    [InlineData(HttpStatusCode.BadRequest, "refused the request")]
    public async Task Errors_are_actionable_and_carry_neither_the_key_nor_the_response_body(HttpStatusCode status, string expected)
    {
        var (client, _) = Build((_, _) => Json("""{"error":{"message":"secret detail sk_test_leak"}}""", status));

        var act = () => client.CreateProductAsync(Key, "base", "Base", default);

        var thrown = await act.Should().ThrowAsync<SetupProbeException>();
        thrown.Which.Message.Should().Contain(expected).And.NotContain(Key).And.NotContain("sk_test_leak");
    }

    [Fact]
    public async Task A_network_failure_is_an_actionable_error()
    {
        var client = new StripeProvisioningClient(new HttpClient(new Throwing()) { BaseAddress = new Uri("https://stripe.example.test/") });

        var act = () => client.FindPriceAsync(Key, "x", default);

        (await act.Should().ThrowAsync<SetupProbeException>()).WithMessage("*Could not reach Stripe*");
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("down");
    }
}
