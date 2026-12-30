using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Features.Users;
using FluentAssertions;
using Npgsql;

namespace FlowLedger.Api.Tests.Security;

/// <summary>
/// Roles on the wire (#353): a host with <c>Tenancy:Roles:Enabled</c> and a tenant signing key. Every request names its acting login in a signed
/// <c>X-Login-Id</c>; the role of that login in the tenant decides the answer. Authorization runs before the endpoint, so 403 means "refused for the role"
/// and anything else means the role was sufficient (the body is not under test here).
/// </summary>
[Collection("ApiIntegration")]
public sealed class TenantRoleEnforcementTests(RolesApiFactory factory, FlowLedgerApiFactory flagOffFactory)
{
    private sealed record Resolved(Guid UserId, Guid TenantId, bool Created);

    private sealed record CodeResponse(string Code, string Role);

    private sealed record Actor(Guid TenantId, Guid LoginId);

    private static string NewIssuer() => "https://idp.test/" + Guid.NewGuid();

    private HttpRequestMessage Request(HttpMethod method, string path, Actor? actor, Guid? tenant = null, string? loginSigOverride = null, Guid? loginOverride = null, object? body = null)
    {
        var tenantId = actor?.TenantId ?? tenant ?? FlowLedgerApiFactory.DemoTenantId;
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        request.Headers.Add("X-Tenant-Id", tenantId.ToString());
        var pathOnly = path.Split('?')[0];
        var tenantSig = TenantAssertion.SignV2(RolesApiFactory.SigningKey, tenantId, factory.ServerNow, method.Method, pathOnly, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        request.Headers.Add("X-Tenant-Sig", tenantSig);
        if ((loginOverride ?? actor?.LoginId) is { } login)
        {
            request.Headers.Add("X-Login-Id", login.ToString());
            request.Headers.Add("X-Login-Sig", loginSigOverride ?? TenantAssertion.SignLogin(RolesApiFactory.SigningKey, tenantId, login, tenantSig, method.Method, pathOnly));
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private async Task<HttpStatusCode> Status(HttpMethod method, string path, Actor? actor, object? body = null)
    {
        using var response = await factory.CreateClient().SendAsync(Request(method, path, actor, body: body));
        return response.StatusCode;
    }

    private async Task<Actor> NewOwnerAsync()
    {
        using var response = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, "/api/users/resolve", null, tenant: Guid.NewGuid(), body: new { issuer = NewIssuer(), subject = "owner" }));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolved = (await response.Content.ReadFromJsonAsync<Resolved>(Json))!;
        return new Actor(resolved.TenantId, resolved.UserId);
    }

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>A brand-new login (own tenant) that redeems a code issued by <paramref name="owner"/> with <paramref name="role"/>.</summary>
    private async Task<Actor> AddLoginAsync(Actor issuer, TenantRole role)
    {
        using var resolve = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, "/api/users/resolve", null, tenant: Guid.NewGuid(), body: new { issuer = NewIssuer(), subject = "joiner" }));
        var joiner = (await resolve.Content.ReadFromJsonAsync<Resolved>(Json))!;
        var own = new Actor(joiner.TenantId, joiner.UserId);

        using var codeResponse = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, $"/api/users/link-code?role={role.ToWire()}", issuer));
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var code = (await codeResponse.Content.ReadFromJsonAsync<CodeResponse>(Json))!;
        code.Role.Should().Be(role.ToWire());

        using var redeem = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, "/api/users/link", own, body: new { userId = own.LoginId, code = code.Code }));
        redeem.StatusCode.Should().Be(HttpStatusCode.OK);
        return new Actor(issuer.TenantId, own.LoginId);
    }

    [Fact]
    public async Task Viewer_reads_but_cannot_write_or_touch_the_account()
    {
        var owner = await NewOwnerAsync();
        var viewer = await AddLoginAsync(owner, TenantRole.Viewer);

        (await Status(HttpMethod.Get, "/api/accounts", viewer)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Get, "/api/status", viewer)).Should().Be(HttpStatusCode.OK, "every page loads this");
        (await Status(HttpMethod.Get, "/api/integrations/link-options", viewer)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Post, "/api/integrations/simplefin", viewer, new { credential = "invalid" })).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/integrations/simplefin/preview", viewer, new { credential = "invalid" })).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/integrations/simplefin/select", viewer, new { })).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/strategies/simulate/fire", viewer, new { })).Should().NotBe(HttpStatusCode.Forbidden, "simulations only compute");
        (await Status(HttpMethod.Post, "/api/accounts", viewer, new { name = "x", accountType = "Checking", startingBalance = 0, currency = "USD" })).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/account/export", viewer)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/account/delete-my-data", viewer, new { confirmation = "DELETE MY DATA" })).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Member_writes_the_ledger_but_cannot_manage_integrations_or_the_account()
    {
        var owner = await NewOwnerAsync();
        var member = await AddLoginAsync(owner, TenantRole.Member);

        (await Status(HttpMethod.Post, "/api/accounts", member, new { name = "x", accountType = "Checking", startingBalance = 0, currency = "USD" })).Should().NotBe(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/integrations", member)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/users/link-code", member)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/account/export", member)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/account/delete-my-data", member, new { confirmation = "DELETE MY DATA" })).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_manages_integrations_and_invites_members_but_is_not_the_owner()
    {
        var owner = await NewOwnerAsync();
        var admin = await AddLoginAsync(owner, TenantRole.Admin);

        (await Status(HttpMethod.Get, "/api/integrations", admin)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Post, "/api/users/link-code?role=member", admin)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Post, "/api/users/link-code?role=viewer", admin)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Post, "/api/users/link-code?role=admin", admin)).Should().Be(HttpStatusCode.Forbidden, "only an owner invites an admin");
        (await Status(HttpMethod.Post, "/api/users/link-code?role=owner", admin)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/account/export", admin)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Put, $"/api/users/identities/{owner.LoginId}/role/viewer", admin)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Delete, $"/api/users/identities/{owner.LoginId}", admin)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Owner_exports_and_gets_a_400_for_an_unknown_role_name()
    {
        var owner = await NewOwnerAsync();
        (await Status(HttpMethod.Get, "/api/account/export", owner)).Should().NotBe(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Post, "/api/users/link-code?role=superuser", owner)).Should().Be(HttpStatusCode.BadRequest);
        (await Status(HttpMethod.Put, $"/api/users/identities/{owner.LoginId}/role/superuser", owner)).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_request_without_a_login_or_with_another_tenants_login_is_refused()
    {
        var owner = await NewOwnerAsync();
        var stranger = await NewOwnerAsync();

        (await Status(HttpMethod.Get, "/api/accounts", new Actor(owner.TenantId, Guid.Empty))).Should().Be(HttpStatusCode.Forbidden, "no acting login");
        using var noLogin = await factory.CreateClient().SendAsync(Request(HttpMethod.Get, "/api/accounts", null, tenant: owner.TenantId));
        noLogin.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/accounts", new Actor(owner.TenantId, stranger.LoginId))).Should().Be(HttpStatusCode.Forbidden, "that login belongs to a different tenant");
    }

    [Fact]
    public async Task The_login_header_must_be_signed_for_this_request()
    {
        var owner = await NewOwnerAsync();

        using var forged = await factory.CreateClient().SendAsync(Request(HttpMethod.Get, "/api/accounts", owner, loginSigOverride: "00".PadRight(64, '0')));
        forged.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A valid signature for one path cannot be reused on another (the MAC binds the path).
        var tenantSig = TenantAssertion.SignV2(RolesApiFactory.SigningKey, owner.TenantId, factory.ServerNow, "GET", "/api/accounts", "0123456789abcdef0123456789abcdef");
        using var elsewhere = new HttpRequestMessage(HttpMethod.Get, "/api/accounts");
        elsewhere.Headers.Add("Authorization", $"Bearer {FlowLedgerApiFactory.DevApiKey}");
        elsewhere.Headers.Add("X-Tenant-Id", owner.TenantId.ToString());
        elsewhere.Headers.Add("X-Tenant-Sig", tenantSig);
        elsewhere.Headers.Add("X-Login-Id", owner.LoginId.ToString());
        elsewhere.Headers.Add("X-Login-Sig", TenantAssertion.SignLogin(RolesApiFactory.SigningKey, owner.TenantId, owner.LoginId, tenantSig, "GET", "/api/budgets"));
        (await factory.CreateClient().SendAsync(elsewhere)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Owner_changes_roles_the_last_owner_stays_and_ownership_transfers()
    {
        var owner = await NewOwnerAsync();
        var spouse = await AddLoginAsync(owner, TenantRole.Member);

        (await Status(HttpMethod.Put, $"/api/users/identities/{spouse.LoginId}/role/viewer", owner)).Should().Be(HttpStatusCode.OK);
        (await Status(HttpMethod.Post, "/api/accounts", spouse, new { name = "x", accountType = "Checking", startingBalance = 0, currency = "USD" })).Should().Be(HttpStatusCode.Forbidden, "the demotion takes effect immediately");

        (await Status(HttpMethod.Put, $"/api/users/identities/{owner.LoginId}/role/admin", owner)).Should().Be(HttpStatusCode.Conflict, "the last owner cannot be demoted");
        (await Status(HttpMethod.Delete, $"/api/users/identities/{owner.LoginId}", owner)).Should().Be(HttpStatusCode.Conflict);
        (await Status(HttpMethod.Put, $"/api/users/identities/{Guid.NewGuid()}/role/viewer", owner)).Should().Be(HttpStatusCode.NotFound);

        (await Status(HttpMethod.Post, $"/api/users/identities/{owner.LoginId}/make-owner", owner)).Should().Be(HttpStatusCode.BadRequest);
        (await Status(HttpMethod.Post, $"/api/users/identities/{owner.LoginId}/make-owner", spouse)).Should().Be(HttpStatusCode.Forbidden, "a viewer cannot transfer anything");
        (await Status(HttpMethod.Post, $"/api/users/identities/{spouse.LoginId}/make-owner", owner)).Should().Be(HttpStatusCode.OK);

        // Roles swapped: the former owner is now an admin and can no longer export; the spouse can.
        (await Status(HttpMethod.Get, "/api/account/export", owner)).Should().Be(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/account/export", spouse)).Should().NotBe(HttpStatusCode.Forbidden);
        (await Status(HttpMethod.Get, "/api/integrations", owner)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unlinked_login_still_gets_the_definite_list_so_its_session_can_be_signed_out()
    {
        var owner = await NewOwnerAsync();
        var member = await AddLoginAsync(owner, TenantRole.Member);
        (await Status(HttpMethod.Delete, $"/api/users/identities/{member.LoginId}", owner)).Should().Be(HttpStatusCode.NoContent);

        // The Web app revalidates the old session against the OLD tenant, naming the unlinked login. 200 plus a list without it means "sign out";
        // a 403 would be read as "API unreachable" and keep the stale session alive.
        using var response = await factory.CreateClient().SendAsync(Request(HttpMethod.Get, "/api/users/identities", member));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var logins = await response.Content.ReadFromJsonAsync<List<System.Text.Json.JsonElement>>(Json);
        logins!.Select(l => l.GetProperty("userId").GetGuid()).Should().NotContain(member.LoginId).And.Contain(owner.LoginId);
    }

    [Fact]
    public async Task A_login_can_only_redeem_a_code_for_itself()
    {
        var owner = await NewOwnerAsync();
        var admin = await AddLoginAsync(owner, TenantRole.Admin);
        var victim = await AddLoginAsync(owner, TenantRole.Member);
        var other = await NewOwnerAsync();

        using var codeResponse = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, "/api/users/link-code?role=viewer", other));
        var code = (await codeResponse.Content.ReadFromJsonAsync<CodeResponse>(Json))!.Code;

        (await Status(HttpMethod.Post, "/api/users/link", admin, new { userId = victim.LoginId, code })).Should().Be(HttpStatusCode.Forbidden, "an admin must not be able to move another login away");
    }

    [Fact]
    public async Task The_last_owner_cannot_walk_away_by_redeeming_a_code_for_another_tenant()
    {
        var owner = await NewOwnerAsync();
        await AddLoginAsync(owner, TenantRole.Member);
        var other = await NewOwnerAsync();

        using var codeResponse = await factory.CreateClient().SendAsync(Request(HttpMethod.Post, "/api/users/link-code", other));
        var code = (await codeResponse.Content.ReadFromJsonAsync<CodeResponse>(Json))!.Code;
        (await Status(HttpMethod.Post, "/api/users/link", owner, new { userId = owner.LoginId, code })).Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Role_changes_and_code_roles_are_audited_with_the_acting_login_and_the_role()
    {
        var owner = await NewOwnerAsync();
        var spouse = await AddLoginAsync(owner, TenantRole.Member);
        await Status(HttpMethod.Put, $"/api/users/identities/{spouse.LoginId}/role/admin", owner);

        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT action, actor, target FROM audit_events WHERE tenant_id = @t ORDER BY occurred_utc", conn);
        cmd.Parameters.AddWithValue("t", owner.TenantId);
        var rows = new List<(string Action, string Actor, string? Target)>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        rows.Should().Contain(r => r.Action == "user.link_code" && r.Target!.EndsWith("?role=member", StringComparison.Ordinal));
        rows.Should().Contain(r => r.Action == "user.role_change" && r.Target!.EndsWith("/role/admin", StringComparison.Ordinal) && r.Actor.Contains($"login={owner.LoginId:N}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_roles_off_nothing_is_restricted_and_the_role_routes_do_not_exist()
    {
        using var resolve = await flagOffFactory.CreateAuthenticatedClient(Guid.NewGuid()).PostAsJsonAsync("/api/users/resolve", new { issuer = NewIssuer(), subject = "solo" });
        var solo = (await resolve.Content.ReadFromJsonAsync<Resolved>(Json))!;
        var client = flagOffFactory.CreateAuthenticatedClient(solo.TenantId);

        (await client.GetAsync("/api/account/export")).StatusCode.Should().NotBe(HttpStatusCode.Forbidden, "no login header, no role check");
        (await client.PutAsync($"/api/users/identities/{solo.UserId}/role/viewer", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/users/identities/{solo.UserId}/make-owner", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var logins = await client.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/users/identities");
        logins!.Single().GetProperty("role").GetString().Should().Be("owner");
    }
}
