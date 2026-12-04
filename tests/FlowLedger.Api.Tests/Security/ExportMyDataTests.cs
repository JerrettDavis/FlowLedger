using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlowLedger.TestSupport.Builders;
using FluentAssertions;
using Npgsql;

namespace FlowLedger.Api.Tests.Security;

/// <summary>#316: any signed-in tenant may download their OWN data; the route takes no scope and can never return another tenant's rows.</summary>
[Collection("ApiIntegration")]
public sealed class ExportMyDataTests(FlowLedgerApiFactory factory) : IAsyncLifetime
{
    private const string Route = "/api/account/export";

    public Task InitializeAsync() => factory.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record ResolveBody(Guid TenantId);

    private async Task<Guid> NewUserTenantAsync()
    {
        var resp = await factory.CreateAuthenticatedClient().PostAsJsonAsync("/api/users/resolve",
            new { issuer = "https://idp.test/" + Guid.NewGuid(), subject = "person", email = (string?)null, displayName = "x" });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ResolveBody>())!.TenantId;
    }

    private static async Task AddAccountAsync(HttpClient client, string name) =>
        (await client.PostAsJsonAsync("/api/accounts", CreateAccountRequestBuilder.A().Named(name).StartingAt(10m).Build()))
            .StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);

    private static async Task<Dictionary<string, string>> UnzipAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var files = new Dictionary<string, string>();
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            files[entry.FullName] = await reader.ReadToEndAsync();
        }

        return files;
    }

    [Fact]
    public async Task A_tenant_owner_downloads_only_their_own_rows_and_a_probing_query_string_changes_nothing()
    {
        var tenantA = await NewUserTenantAsync();
        var tenantB = await NewUserTenantAsync();
        var a = factory.CreateAuthenticatedClient(tenantA);
        var b = factory.CreateAuthenticatedClient(tenantB);
        await AddAccountAsync(a, "Alpha-only-checking");
        await AddAccountAsync(b, "Bravo-only-savings");

        // A tries to widen the export to B and to the whole database: the route has no such parameters.
        var files = await UnzipAsync(await a.GetAsync($"{Route}?tenantId={tenantB}&scope=all"));

        var everything = string.Concat(files.Values);
        everything.Should().Contain("Alpha-only-checking");
        everything.Should().NotContain("Bravo-only-savings", "another tenant's rows are never in the bundle");
        everything.Should().NotContain(tenantB.ToString("D"), "no row carries the other tenant's id");
        using var manifest = JsonDocument.Parse(files["manifest.json"]);
        manifest.RootElement.GetProperty("TenantId").GetGuid().Should().Be(tenantA, "the bundle is stamped as A's single-tenant export");

        var bFiles = await UnzipAsync(await b.GetAsync(Route));
        string.Concat(bFiles.Values).Should().Contain("Bravo-only-savings").And.NotContain("Alpha-only-checking");
    }

    [Fact]
    public async Task The_household_tenant_gets_a_tenant_scoped_bundle_not_the_whole_database()
    {
        var other = await NewUserTenantAsync();
        await AddAccountAsync(factory.CreateAuthenticatedClient(other), "Other-tenant-account");
        var household = factory.CreateAuthenticatedClient(FlowLedgerApiFactory.DemoTenantId);

        var files = await UnzipAsync(await household.GetAsync($"{Route}?scope=all"));

        string.Concat(files.Values).Should().NotContain("Other-tenant-account");
    }

    [Fact]
    public async Task An_export_leaves_a_tenant_less_operator_audit_row_that_does_not_name_the_tenant()
    {
        var tenant = await NewUserTenantAsync();
        (await factory.CreateAuthenticatedClient(tenant).GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var own = new NpgsqlCommand("SELECT count(*) FROM audit_events WHERE action = 'tenant.self_export' AND tenant_id = @t", conn);
        own.Parameters.AddWithValue("t", tenant);
        ((long)(await own.ExecuteScalarAsync())!).Should().Be(1, "the per-tenant row is kept");

        await using var cmd = new NpgsqlCommand("SELECT target, tenant_id FROM audit_events WHERE action = 'operator.account-export' AND target LIKE @p", conn);
        cmd.Parameters.AddWithValue("p", $"tenantRef={FlowLedger.Api.Middleware.AuditMiddleware.TenantRef(tenant)} %");
        await using var r = await cmd.ExecuteReaderAsync();
        (await r.ReadAsync()).Should().BeTrue();
        r.GetString(0).Should().NotContain(tenant.ToString("D"));
        r.IsDBNull(1).Should().BeTrue("tenant erasure deletes audit rows by tenant id, so the record must not carry one");
    }

    [Fact]
    public async Task It_needs_credentials()
    {
        (await factory.CreateClient().GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
