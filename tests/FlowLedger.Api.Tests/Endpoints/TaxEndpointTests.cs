using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>End-to-end against real Postgres: the estimator reads the tenant's ledger and applies published IRS figures.</summary>
[Collection("ApiIntegration")]
public sealed class TaxEndpointTests(FlowLedgerApiFactory factory) : IAsyncLifetime
{
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await factory.ResetAsync();
        _client = factory.CreateAuthenticatedClient();
    }

    public Task DisposeAsync() => Task.CompletedTask;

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

        var response = await _client.PostAsJsonAsync("/api/tax/estimate", new { year = factory.ServerNow.Year, filingStatus = "Single" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ledger = doc.RootElement.GetProperty("ledger");
        ledger.GetProperty("transactionsRead").GetInt32().Should().BeGreaterThan(0);
        doc.RootElement.GetProperty("incomeFromLedger").GetBoolean().Should().BeTrue();
        var inputs = doc.RootElement.GetProperty("inputs");
        inputs.GetProperty("wages").GetDecimal().Should().Be(ledger.GetProperty("projectedIncome").GetDecimal());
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
