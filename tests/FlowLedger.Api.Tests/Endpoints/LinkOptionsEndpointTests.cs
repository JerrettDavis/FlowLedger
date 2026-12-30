using System.Net;
using System.Text.Json;
using FluentAssertions;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>
/// "Connect bank" asks which connectors the signed-in user can link with, so the UI can offer a choice when several are configured
/// and never hands a user an operator-held connector that is not theirs.
/// </summary>
[Collection("ApiIntegration")]
public sealed class LinkOptionsEndpointTests(FlowLedgerApiFactory plain, ConnectorProbeApiFactory quiltt) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await plain.ResetAsync();
        await quiltt.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<List<JsonElement>> OptionsAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/integrations/link-options");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task With_only_the_simulated_connector_there_is_nothing_to_link()
        => (await OptionsAsync(plain.CreateAuthenticatedClient())).Should().BeEmpty();

    [Fact]
    public async Task An_enabled_quiltt_connector_is_offered_as_the_embedded_flow_to_the_household()
    {
        var options = await OptionsAsync(quiltt.CreateAuthenticatedClient());

        var only = options.Should().ContainSingle().Subject;
        only.GetProperty("id").GetString().Should().Be("Quiltt");
        only.GetProperty("flow").GetString().Should().Be("embedded");
    }

    [Fact]
    public async Task Quiltt_is_per_user_so_another_tenant_is_offered_it_too()
        => (await OptionsAsync(quiltt.CreateAuthenticatedClient(Guid.NewGuid()))).Select(o => o.GetProperty("id").GetString()).Should().Equal("Quiltt");
}
