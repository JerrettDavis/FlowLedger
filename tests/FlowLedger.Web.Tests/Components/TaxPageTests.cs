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

/// <summary>The tax estimate page: renders the API's estimate (totals, what is still due, quarterly schedule, assumptions).</summary>
public sealed class TaxPageTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Estimate, Encoding.UTF8, "application/json") };
        }
    }

    private const string Estimate = """
        {"estimate":{"year":2026,"filingStatus":"Single","grossIncome":100000,"adjustedGrossIncome":100000,"deduction":16100,"itemizing":false,
          "taxableIncome":83900,"marginalRate":0.22,"incomeTax":13170,"selfEmploymentTax":0,"additionalMedicareTax":0,"netInvestmentIncomeTax":0,
          "childTaxCredit":0,"ficaWithheld":7650,"stateTax":0,"totalTax":20820,"effectiveRate":0.2082,"federalLiability":13170,"federalPaidToDate":5000,
          "federalRemaining":8170,"safeHarborRequired":11853,"estimatedPaymentRemaining":6853,
          "quarterly":[{"dueDate":"2026-04-15","amount":0,"past":true},{"dueDate":"2027-01-15","amount":6853,"past":false}],
          "lines":[{"label":"Federal income tax","amount":13170,"note":null}],
          "assumptions":["Tax year 2026, Single; standard deduction of $16,100."],"disclaimer":"Estimate for planning only. Not tax advice."},
         "ledger":{"year":2026,"asOf":"2026-11-30","incomeToDate":91000,"projectedIncome":100000,"federalTaxPaid":5000,"stateTaxPaid":0,"transactionsRead":40},
         "inputs":{"wages":100000,"selfEmploymentNetIncome":0,"federalPaidToDate":5000},"incomeFromLedger":true,"warnings":["No federal tax payments found."],"supportedYears":[2025,2026],
         "profile":{"filingStatus":"HeadOfHousehold","stateRatePercent":4.5,"qualifyingChildren":2,"age65Count":1,"priorYearTotalTax":null},"profileSaved":true,
         "suggestions":[{"kind":"Payment","title":"Make an estimated payment of $6,853 by Jan 15","detail":"You still need $6,853 to reach the safe harbor.","amount":6853,"estimatedSavings":null,"by":"2027-01-15"},
          {"kind":"Retirement","title":"Consider $5,000 more into a 401(k) or other pre-tax plan","detail":"Each pre-tax dollar saves about 26.5% in tax.","amount":5000,"estimatedSavings":1325,"by":"2026-12-31"}],
         "deductions":{"sources":[{"kind":"Charity","categoryPath":"Giving/Church Donations","amount":1500}],"candidates":{"mortgageInterest":0,"stateLocalTaxes":0,"charity":1500,"medical":0},"businessExpenses":6000}}
        """;

    private readonly Handler _handler = new();

    private IRenderedComponent<TaxPage> RenderPage()
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(_handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Render<TaxPage>();
    }

    [Fact]
    public void Shows_suggestions_with_estimated_savings()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Find("[data-testid=tax-suggestions]"));
        cut.FindAll("[data-testid=tax-suggestion]").Should().HaveCount(2);
        cut.Markup.Should().Contain("Make an estimated payment of $6,853 by Jan 15").And.Contain("Could save about $1,325.00");
    }

    [Fact]
    public void Hints_at_business_spend_found_in_categories_without_applying_it()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Find("[data-testid=tax-business-hint]"));
        cut.Find("[data-testid=tax-business-hint]").TextContent.Should().Contain("$6,000.00").And.Contain("not subtracted automatically");
    }

    [Fact]
    public void Renders_totals_amount_due_quarterly_schedule_and_assumptions()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Total tax burden (2026)"));
        cut.Markup.Should().Contain("$20,820.00").And.Contain("$8,170.00").And.Contain("$6,853.00");
        cut.Markup.Should().Contain("Jan 15, 2027").And.Contain("(past)");
        cut.Markup.Should().Contain("standard deduction of $16,100").And.Contain("Not tax advice");
        cut.Markup.Should().Contain("No federal tax payments found.");
        cut.Find("[data-testid=tax-profile-summary]").TextContent.Should().Contain("Head of household").And.Contain("2 children").And.Contain("Edit tax profile");
        cut.Find("[data-testid=tax-deductions]").TextContent.Should().Contain("Deductions found");
        cut.Markup.Should().Contain("Giving/Church Donations").And.Contain("$1,500.00");
    }

    [Fact]
    public void Leaves_demographics_to_the_saved_profile_and_blank_income_null()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => _handler.Bodies.Should().NotBeEmpty());

        _handler.Bodies[0].Should().Contain("\"filingStatus\":null").And.Contain("\"wages\":null").And.Contain("\"qualifyingChildren\":null");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
