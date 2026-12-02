using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>The tax profile settings page: loads the saved profile and saves edits.</summary>
public sealed class TaxSettingsPageTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            const string profile = """{"filingStatus":"MarriedFilingJointly","stateRatePercent":3.5,"qualifyingChildren":2,"age65Count":1,"priorYearTotalTax":null}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(profile, Encoding.UTF8, "application/json") };
        }
    }

    private readonly Handler _handler = new();

    private IRenderedComponent<TaxSettingsPage> RenderPage()
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(_handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Render<TaxSettingsPage>();
    }

    [Fact]
    public void Loads_the_saved_profile_into_the_form()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Filing status"));
        cut.Markup.Should().Contain("Married filing jointly");
        cut.Markup.Should().Contain("no name, birth date or");
    }

    [Fact]
    public void Offers_to_fill_expected_income_from_a_pay_stub()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Fill expected income from a pay stub"));
        cut.Markup.Should().Contain("Pay date of this stub").And.Contain("Federal taxable earnings, year to date");
    }

    [Fact]
    public void Save_puts_the_profile()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => cut.Find("button[aria-label='Save tax profile']"));

        cut.Find("button[aria-label='Save tax profile']").Click();

        cut.WaitForAssertion(() => _handler.Calls.Should().Contain(c => c.Method == HttpMethod.Put
            && c.Body.Contains("\"filingStatus\":\"MarriedFilingJointly\"") && c.Body.Contains("\"qualifyingChildren\":2")));
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
