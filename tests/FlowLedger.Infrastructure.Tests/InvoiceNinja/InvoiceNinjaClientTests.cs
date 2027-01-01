using System.Net;
using FlowLedger.Application.Features.Integrations.Hosts;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FlowLedger.Infrastructure.InvoiceNinja;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace FlowLedger.Infrastructure.Tests.InvoiceNinja;

/// <summary>The <c>/api/v1/ping</c> client against the Task 5 fixtures (docs/integrations/invoice-ninja-api-notes.md), through the real guarded transport.</summary>
public sealed class InvoiceNinjaClientTests
{
    private const string Token = "inv-TOKEN-0f9e8d7c6b5a";

    [Fact]
    public async Task Ping_sends_required_headers()
    {
        using var rig = new InvoiceNinjaRig();

        var ping = await rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        ping.Should().Be(new FlowLedger.Infrastructure.InvoiceNinja.InvoiceNinjaPing("Example Co", "Test User"));
        var sent = rig.Server.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Get);
        sent.RequestUri.Should().Be(new Uri("https://invoicing.co/api/v1/ping"));
        sent.Headers.GetValues("X-API-TOKEN").Should().Equal(Token);
        sent.Headers.GetValues("X-Requested-With").Should().Equal("XMLHttpRequest");
        sent.Headers.Accept.Should().ContainSingle(a => a.MediaType == "application/json");
    }

    [Fact]
    public async Task A_503_is_not_retried_so_a_revocation_during_backoff_sends_no_second_token()
    {
        // With the API's default HttpClient resilience, a retry would re-send the already-checked request without passing the host gate again.
        using var rig = new InvoiceNinjaRig(serviceDefaults: true);
        rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Approved;
        rig.Server.Respond = _ =>
        {
            rig.Store.Decisions[InvoiceNinjaRig.Approved] = HostStatus.Revoked;   // the operator revokes while the client would back off
            return InvoiceNinjaRig.Json(HttpStatusCode.ServiceUnavailable, "{}");
        };

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Approved, Token, false, CancellationToken.None);

        await act.Should().ThrowAsync<TransientProviderException>();
        rig.Server.Requests.Count(r => r.Headers.Contains("X-API-TOKEN")).Should().Be(1, "no request after the revocation may carry the token");
        rig.Ledger.Calls.Should().ContainSingle("the call guard records the one real attempt");
    }

    [Fact]
    public void Plugin_and_probe_clients_never_retry_and_never_keep_cookies()
    {
        // The real wiring (no stubbed primary handler) under the API's default HttpClient resilience.
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        var config = new ConfigurationBuilder().Build();
        DependencyInjection.AddPluginHosts(services, config);
        DependencyInjection.AddInvoiceNinja(services);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        foreach (var name in new[] { PluginHttpClients.Name(InvoiceNinjaPlugin.Id, false), PluginHttpClients.Name(InvoiceNinjaPlugin.Id, true), HostProbe.HttpClientName })
        {
            var chain = new List<HttpMessageHandler>();
            HttpMessageHandler? handler = factory.CreateHandler(name);
            while (handler is not null)
            {
                chain.Add(handler);
                handler = (handler as DelegatingHandler)?.InnerHandler;
            }

            chain.Should().NotContain(h => h is ResilienceHandler, $"{name}: a retry would skip the host gate that runs before the pipeline");
            // Pooled across tenants: a cookie one tenant's server set must never be replayed on another tenant's request.
            var primary = chain.Last().Should().BeOfType<SocketsHttpHandler>().Which;
            primary.UseCookies.Should().BeFalse(name);
            // A proxy would make the connect guard check the proxy's address (and let the proxy resolve the name), not the approved destination.
            primary.UseProxy.Should().BeFalse(name);
            primary.Proxy.Should().BeNull(name);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]      // what Invoice Ninja really sends for a bad token (ping-401.json holds that 403 body)
    [InlineData(HttpStatusCode.Unauthorized)]   // what its docs claim
    public async Task Ping_401_is_token_error(HttpStatusCode status)
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ => InvoiceNinjaRig.Json(status, InvoiceNinjaRig.Fixture("ping-401.json"));

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<PluginValidationException>()).Which;
        error.Field.Should().Be("token");
        error.Message.Should().Be("Invoice Ninja rejected this token.");
    }

    [Fact]
    public async Task Ping_429_is_rate_limited()
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ =>
        {
            var response = InvoiceNinjaRig.Json(HttpStatusCode.TooManyRequests, """{"message":"Rate limit exceeded."}""");
            response.Headers.TryAddWithoutValidation("Retry-After", "30");
            return response;
        };

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<RateLimitedProviderException>()).Which;
        error.Kind.Should().Be(ProviderIssueKind.RateLimited);
        error.RetryAfter.Should().Be(TestClock.Instant.AddSeconds(30), "Retry-After deltas are measured from the injected clock");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Ping_5xx_is_provider_unavailable(HttpStatusCode status)
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ => InvoiceNinjaRig.Json(status, "{}");

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        (await act.Should().ThrowAsync<TransientProviderException>()).Which.Kind.Should().Be(ProviderIssueKind.ProviderUnavailable);
    }

    [Fact]
    public async Task Timeout_is_provider_unavailable()
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ => throw new TaskCanceledException("timed out", new TimeoutException());

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        (await act.Should().ThrowAsync<TransientProviderException>()).Which.Kind.Should().Be(ProviderIssueKind.ProviderUnavailable);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, """{"user_name":"no company"}""")]
    [InlineData(HttpStatusCode.Found, "")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    public async Task Answer_that_is_not_Invoice_Ninja_is_a_base_url_error(HttpStatusCode status, string body)
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ => InvoiceNinjaRig.Json(status, body);

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginValidationException>()).Which.Field.Should().Be("baseUrl");
    }

    [Fact]
    public async Task Response_over_256KB_is_refused()
    {
        using var rig = new InvoiceNinjaRig();
        rig.Server.Respond = _ => InvoiceNinjaRig.Json(HttpStatusCode.OK, $$"""{"company_name":"{{new string('x', 300 * 1024)}}","user_name":"u"}""");

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        await act.Should().ThrowAsync<ProviderException>();
    }

    [Fact]
    public async Task Unapproved_host_is_refused_before_any_call()
    {
        using var rig = new InvoiceNinjaRig();

        var act = () => rig.Client.PingAsync("https://unlisted.example.com", Token, false, CancellationToken.None);

        await act.Should().ThrowAsync<PluginHostBlockedException>();
        rig.Server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Calls_go_through_the_connector_call_guard()
    {
        using var rig = new InvoiceNinjaRig();

        await rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        var call = rig.Ledger.Calls.Should().ContainSingle().Subject;
        call.Provider.Should().Be("invoice-ninja");
        call.Path.Should().Be("/api/v1/ping");
    }

    [Fact]
    public async Task Kill_switch_stops_calls()
    {
        using var rig = new InvoiceNinjaRig();
        rig.Config["InvoiceNinja:CallsPaused"] = "true";
        ((Microsoft.Extensions.Configuration.IConfigurationRoot)rig.Config).Reload();

        var act = () => rig.Client.PingAsync(InvoiceNinjaRig.Official, Token, false, CancellationToken.None);

        await act.Should().ThrowAsync<ProviderCallBudgetExceededException>();
        rig.Server.Requests.Should().BeEmpty();
    }
}
