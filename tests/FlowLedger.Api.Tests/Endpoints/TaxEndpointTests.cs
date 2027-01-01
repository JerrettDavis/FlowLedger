using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowLedger.TestSupport;
using FlowLedger.TestSupport.Builders;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// End-to-end against real Postgres: the estimator reads the tenant's ledger and applies published IRS figures.
/// The host runs on <see cref="TestClock.Provider"/> so "this year" is a supported tax year whatever the real date is; published figures exist
/// only for the years in <c>TaxYearParameters.SupportedYears</c>, and the wall clock would outrun them.
/// </summary>
[Collection("ApiIntegration")]
public sealed class TaxEndpointTests(FlowLedgerApiFactory factory) : IAsyncLifetime
{
    private static readonly DateTimeOffset ServerNow = TestClock.Instant;
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await factory.ResetAsync();
        _host = factory.WithClock(TestClock.Provider);
        _client = FlowLedgerApiFactory.Authenticate(_host.CreateClient());
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Estimate_lists_the_supported_tax_years()
    {
        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = 2026, filingStatus = "Single", wages = 1000 });

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("supportedYears").EnumerateArray().Select(y => y.GetInt32()).Should().Contain([2025, 2026]);
    }

    [Fact]
    public async Task Entered_wages_produce_the_published_bracket_result()
    {
        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = 2026, filingStatus = "Single", wages = 100_000 });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var e = doc.RootElement.GetProperty("estimate");
        e.GetProperty("taxableIncome").GetDecimal().Should().Be(83_900m);
        e.GetProperty("incomeTax").GetDecimal().Should().Be(13_170m);
        e.GetProperty("disclaimer").GetString().Should().Contain("Not tax advice");
        doc.RootElement.GetProperty("incomeFromLedger").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Blank_income_falls_back_to_the_ledger_and_an_empty_tenant_is_zero()
    {
        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { filingStatus = "MarriedFilingJointly" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("incomeFromLedger").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("estimate").GetProperty("totalTax").GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task Synced_deposits_feed_the_estimate_when_income_is_left_blank()
    {
        await _client.PostAsync("/api/connect", null);
        await _client.PostAsync("/api/sync", null);

        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = ServerNow.Year, filingStatus = "Single" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ledger = doc.RootElement.GetProperty("ledger");
        ledger.GetProperty("transactionsRead").GetInt32().Should().BeGreaterThan(0);
        doc.RootElement.GetProperty("incomeFromLedger").GetBoolean().Should().BeTrue();
        var inputs = doc.RootElement.GetProperty("inputs");
        inputs.GetProperty("wages").GetDecimal().Should().Be(ledger.GetProperty("projectedIncome").GetDecimal());
    }

    [Fact]
    public async Task Paystub_projection_suggests_profile_income_and_rejects_bad_input()
    {
        var stub = new
        {
            payDate = "2026-12-02",
            frequency = "Weekly",
            grossYtd = 100_000,
            federalTaxableWagesYtd = 92_000,
            retirementYtd = 1_000,
            healthAndOtherPreTaxYtd = 7_000,
            federalWithholdingYtd = 10_000,
            stateWithholdingYtd = 4_000,
            grossPerPeriod = 2_000,
            retirementPerPeriod = 100,
            healthAndOtherPreTaxPerPeriod = 150,
            federalWithholdingPerPeriod = 120,
            stateWithholdingPerPeriod = 70,
        };
        var ok = await _client.PostAsJsonAsync("/api/tax/paystub-projection", stub);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("paychecksRemaining").GetInt32().Should().Be(4);
        var suggested = doc.RootElement.GetProperty("suggested");
        suggested.GetProperty("expectedWages").GetDecimal().Should().Be(108_000m);
        suggested.GetProperty("expectedFederalWithholding").GetDecimal().Should().Be(10_480m);

        var bad = await _client.PostAsJsonAsync("/api/tax/paystub-projection", new { stub.payDate, frequency = "Weekly", grossYtd = -5 });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Profile_defaults_then_round_trips_and_feeds_the_estimate()
    {
        var before = await _client.GetFromJsonAsync<JsonElement>("/api/tax/profile");
        before.GetProperty("filingStatus").GetString().Should().Be("Single");
        before.GetProperty("qualifyingChildren").GetInt32().Should().Be(0);

        var saved = await _client.PutAsJsonAsync("/api/tax/profile",
            new
            {
                filingStatus = "HeadOfHousehold",
                stateRatePercent = 4.5,
                qualifyingChildren = 2,
                age65Count = 1,
                priorYearTotalTax = 7000,
                dependentCareExpenses = 3000,
                priorYearAgi = 120000,
                expectedWages = 100000,
                expectedPreTaxRetirement = 5000,
                expectedSelfEmploymentProfit = 2000,
                expectedOtherIncome = 50,
                expectedFederalWithholding = 9000,
            });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await _client.GetFromJsonAsync<JsonElement>("/api/tax/profile");
        after.GetProperty("filingStatus").GetString().Should().Be("HeadOfHousehold");
        after.GetProperty("priorYearTotalTax").GetDecimal().Should().Be(7000m);
        after.GetProperty("expectedWages").GetDecimal().Should().Be(100000m);
        after.GetProperty("priorYearAgi").GetDecimal().Should().Be(120000m);

        // No filing status in the request: the saved profile applies.
        var estimate = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = 2026, wages = 80_000 });
        using var doc = JsonDocument.Parse(await estimate.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("profileSaved").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("inputs").GetProperty("filingStatus").GetString().Should().Be("HeadOfHousehold");
        doc.RootElement.GetProperty("inputs").GetProperty("qualifyingChildren").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("estimate").GetProperty("additionalStandardDeduction").GetDecimal().Should().Be(2050m);
        // The profile's expected self-employment profit and care costs also feed the estimate.
        doc.RootElement.GetProperty("inputs").GetProperty("selfEmploymentNetIncome").GetDecimal().Should().Be(2000m);
        doc.RootElement.GetProperty("estimate").GetProperty("qbiDeduction").GetDecimal().Should().BeGreaterThan(0m);
        doc.RootElement.GetProperty("estimate").GetProperty("dependentCareCredit").GetDecimal().Should().BeGreaterThan(0m);
    }

    [Theory]
    [InlineData("{\"filingStatus\":\"Single\",\"stateRatePercent\":50}")]
    [InlineData("{\"filingStatus\":\"Single\",\"qualifyingChildren\":-1}")]
    [InlineData("{\"filingStatus\":\"Single\",\"age65Count\":3}")]
    public async Task Invalid_profile_is_a_400_and_is_not_saved(string json)
    {
        var response = await _client.PutAsync("/api/tax/profile", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetFromJsonAsync<JsonElement>("/api/tax/profile")).GetProperty("stateRatePercent").GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task Spending_in_a_user_created_charity_category_feeds_the_deduction_estimate()
    {
        var account = (await (await _client.PostAsJsonAsync("/api/accounts", CreateAccountRequestBuilder.A().Named("Tax Checking").OfType("Checking").StartingAt(5000m).Build()))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var category = (await (await _client.PostAsJsonAsync("/api/categories", CreateCategoryRequestBuilder.A().AtPath("Giving/Church Donations").Named("Church Donations").Build()))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var date = DateOnly.FromDateTime(ServerNow.UtcDateTime);
        var tx = await _client.PostAsJsonAsync("/api/transactions",
            CreateTransactionRequestBuilder.A().OnAccount(account).InCategory(category).WithAmount(1_500m).WithDirection("Debit").Described("Tithe").On(date).PostedOn(date).Build());
        tx.StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = ServerNow.Year, wages = 100_000 });

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var candidates = doc.RootElement.GetProperty("deductions").GetProperty("candidates");
        candidates.GetProperty("charity").GetDecimal().Should().Be(1_500m);
        doc.RootElement.GetProperty("deductions").GetProperty("sources").EnumerateArray()
            .Should().Contain(src => src.GetProperty("categoryPath").GetString() == "Giving/Church Donations");
    }

    [Theory]
    [InlineData("{\"year\":2019,\"filingStatus\":\"Single\"}")]
    [InlineData("{\"filingStatus\":\"Single\",\"wages\":-5}")]
    [InlineData("{\"filingStatus\":\"Single\",\"stateRatePercent\":50}")]
    [InlineData("{\"filingStatus\":\"Single\",\"qualifyingChildren\":99}")]
    public async Task Invalid_input_is_a_400_validation_problem(string json)
    {
        var response = await _client.PostAsync("/api/tax/estimate", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
