using System.Net;
using System.Net.Http.Json;
using FlowLedger.Api.Tests.Builders;
using FlowLedger.TestSupport.Builders;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

[Collection("ApiIntegration")]
public sealed class ImportEndpointTests(FlowLedgerApiFactory factory) : IAsyncLifetime
{
    private HttpClient _client = null!;

    private const string TestCsv =
        "Date,Amount,Description\n" +
        "2026-01-15,50.00,Coffee Shop\n" +
        "2026-01-16,100.00,Grocery Store\n";

    public async Task InitializeAsync()
    {
        await factory.ResetAsync();
        _client = factory.CreateAuthenticatedClient();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Import ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Post_imports_csv_and_returns_200_with_imported_count()
    {
        var account = await CreateAccount();
        var request = ImportRequestBuilder.A().IntoAccount(account.Id).OfCsv(TestCsv).Columns(0, 1, 2).WithHeaderRow(true).Build();

        var response = await _client.PostAsJsonAsync("/api/imports", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var summary = await response.Content.ReadFromJsonAsync<ImportSummaryDto>();
        summary.Should().NotBeNull();
        summary!.ImportedCount.Should().Be(2);
        summary.DuplicateCount.Should().Be(0);
        summary.FailedRowCount.Should().Be(0);
    }

    [Fact]
    public async Task Post_second_import_of_same_csv_deduplicates()
    {
        var account = await CreateAccount();
        var request = ImportRequestBuilder.A().IntoAccount(account.Id).OfCsv(TestCsv).Columns(0, 1, 2).WithHeaderRow(true).Build();

        // First import
        var first = await _client.PostAsJsonAsync("/api/imports", request);
        first.EnsureSuccessStatusCode();

        // Second import — same content
        var second = await _client.PostAsJsonAsync("/api/imports", request);
        second.StatusCode.Should().Be(HttpStatusCode.OK);

        var summary = await second.Content.ReadFromJsonAsync<ImportSummaryDto>();
        summary.Should().NotBeNull();
        summary!.ImportedCount.Should().Be(0);
        summary.DuplicateCount.Should().Be(2);
    }

    [Fact]
    public async Task Imported_rows_store_the_fingerprint_form_the_host_is_configured_for()
    {
        // Wiring proof for FLOWLEDGER_TEST_BLIND_FINGERPRINT=1: the host's own DI, not a test default, decides the stored form.
        using (var scope = factory.Services.CreateScope())
        {
            (scope.ServiceProvider.GetService<FlowLedger.SharedKernel.Encryption.IEnvelopeCipher>() is not null)
                .Should().Be(FlowLedgerApiFactory.BlindFingerprintOn || FlowLedgerApiFactory.ColumnEncryptionOn, "the suite switches must really reach the host (Program reads flags eagerly)");
            scope.ServiceProvider.GetRequiredService<FlowLedger.Application.Abstractions.IFingerprintProtector>().GetType().Name
                .Should().Be(FlowLedgerApiFactory.BlindFingerprintOn ? "BlindFingerprintProtector" : "PassthroughFingerprintProtector");
        }

        var account = await CreateAccount();
        var request = ImportRequestBuilder.A().IntoAccount(account.Id).OfCsv(TestCsv).Columns(0, 1, 2).WithHeaderRow(true).Build();
        (await _client.PostAsJsonAsync("/api/imports", request)).EnsureSuccessStatusCode();

        var stored = new List<string>();
        await using (var conn = new Npgsql.NpgsqlConnection(factory.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand("SELECT fingerprint FROM transactions ORDER BY fingerprint", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored.Add(reader.GetString(0));
            }
        }

        stored.Should().HaveCount(2);
        if (FlowLedgerApiFactory.BlindFingerprintOn)
        {
            stored.Should().OnlyContain(v => v.StartsWith("b1:", StringComparison.Ordinal) && !v.Contains("COFFEE", StringComparison.OrdinalIgnoreCase) && !v.Contains("GROCERY", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            stored.Should().Contain(v => v.Contains("COFFEE SHOP", StringComparison.Ordinal));
        }

        // Same file again through the host: deduplicated whichever form is stored.
        var again = await (await _client.PostAsJsonAsync("/api/imports", request)).Content.ReadFromJsonAsync<ImportSummaryDto>();
        again!.ImportedCount.Should().Be(0);
    }

    [Fact]
    public async Task Imported_transaction_text_is_stored_as_envelopes_only_when_the_text_switch_is_on_and_search_still_finds_it()
    {
        // Wiring proof for FLOWLEDGER_TEST_TRANSACTION_TEXT=1 (issue #296): the host's flags decide what is stored, the API answers the same either way.
        var account = await CreateAccount();
        var request = ImportRequestBuilder.A().IntoAccount(account.Id).OfCsv(TestCsv).Columns(0, 1, 2).WithHeaderRow(true).Build();
        (await _client.PostAsJsonAsync("/api/imports", request)).EnsureSuccessStatusCode();

        var stored = new List<string>();
        await using (var conn = new Npgsql.NpgsqlConnection(factory.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand("SELECT description FROM transactions ORDER BY effective_date", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored.Add(reader.GetString(0));
            }
        }

        stored.Should().HaveCount(2);
        if (FlowLedgerApiFactory.TransactionTextOn)
        {
            stored.Should().OnlyContain(v => v.StartsWith("e1:", StringComparison.Ordinal) && !v.Contains("Coffee", StringComparison.OrdinalIgnoreCase) && !v.Contains("Grocery", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            stored.Should().BeEquivalentTo(["Coffee Shop", "Grocery Store"]);
        }

        var search = await _client.GetAsync("/api/transactions?search=grocery&sort=merchant");
        search.StatusCode.Should().Be(HttpStatusCode.OK);
        (await search.Content.ReadAsStringAsync()).Should().Contain("Grocery Store").And.NotContain("Coffee Shop");
    }

    [Fact]
    public async Task Post_with_empty_csv_content_returns_400()
    {
        var account = await CreateAccount();
        var request = ImportRequestBuilder.A().IntoAccount(account.Id).OfCsv(string.Empty).Build();

        var response = await _client.PostAsJsonAsync("/api/imports", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Post_with_empty_account_id_returns_400()
    {
        var request = ImportRequestBuilder.A().IntoAccount(Guid.Empty).OfCsv(TestCsv).WithHeaderRow(true).Build();

        var response = await _client.PostAsJsonAsync("/api/imports", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ── Unauthenticated ───────────────────────────────────────────────────────

    [Fact]
    public async Task Post_without_auth_returns_401()
    {
        using var anon = factory.CreateClient();
        var request = ImportRequestBuilder.A().OfCsv(TestCsv).Build();

        var response = await anon.PostAsJsonAsync("/api/imports", request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<AccountDto> CreateAccount()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/accounts",
            CreateAccountRequestBuilder.A().Named("Import Test Account").OfType("Checking").StartingAt(0m).Build());
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountDto>())!;
    }

    private sealed record ImportSummaryDto(
        Guid ImportBatchId,
        int ImportedCount,
        int DuplicateCount,
        int FailedRowCount);
}
