using FlowLedger.Api.Auth;
using FlowLedger.Application.Features.Users;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Security;

/// <summary>
/// Policy matrix (#353). Enumerates every endpoint the host maps (billing on, so the optional routes are present) and fails when one has no declared
/// role in <see cref="TenantRoleMatrix"/>: a new route cannot go live without somebody deciding who may call it. Also pins the shape of the matrix
/// (writes need at least Member, the sensitive account actions need Owner) and that the role requirement really is part of every policy in use.
/// </summary>
[Collection("ApiIntegration")]
public sealed class TenantRoleMatrixTests(BillingEnabledApiFactory factory)
{
    private sealed record Route(string Method, string Pattern, string? Name, bool Anonymous, IReadOnlyList<string?> Policies);

    private List<Route> Routes() =>
        factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .SelectMany(e =>
            {
                var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
                var name = e.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
                var anonymous = e.Metadata.GetMetadata<IAllowAnonymous>() is not null;
                var policies = e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
                return methods.Where(m => m is not ("OPTIONS" or "HEAD")).Select(m => new Route(m.ToUpperInvariant(), "/" + e.RoutePattern.RawText!.TrimStart('/'), name, anonymous, policies));
            })
            .ToList();

    [Fact]
    public void Every_protected_endpoint_declares_a_role_in_the_matrix()
    {
        var undeclared = Routes()
            .Where(r => !r.Anonymous && (r.Name is null || !(TenantRoleMatrix.Required.ContainsKey(r.Name) || TenantRoleMatrix.NoLogin.Contains(r.Name))))
            .Select(r => $"{r.Method} {r.Pattern} ({r.Name ?? "unnamed: add .WithName"})")
            .ToList();

        undeclared.Should().BeEmpty("a new route must declare the tenant role it needs in FlowLedger.Api.Auth.TenantRoleMatrix (Viewer reads, Member writes the ledger, Admin integrations/setup/rules/invites, Owner the account itself)");
    }

    [Fact]
    public void Every_matrix_entry_still_names_a_mapped_endpoint()
    {
        var names = Routes().Select(r => r.Name).Where(n => n is not null).ToHashSet();
        TenantRoleMatrix.Required.Keys.Concat(TenantRoleMatrix.NoLogin).Should().OnlyContain(k => names.Contains(k), "a renamed or removed endpoint must leave the matrix too");
    }

    [Fact]
    public void Anonymous_endpoints_never_need_a_role()
    {
        Routes().Where(r => r.Anonymous && r.Name is not null).Should().OnlyContain(r => !TenantRoleMatrix.Required.ContainsKey(r.Name!),
            "an anonymous route carries no login, so a role entry for it would be dead and misleading");
    }

    [Fact]
    public void Writes_need_at_least_Member_unless_they_only_read()
    {
        var weak = Routes()
            .Where(r => !r.Anonymous && r.Name is not null && r.Method != "GET" && TenantRoleMatrix.Required.TryGetValue(r.Name, out var role) && role < TenantRole.Member)
            .Where(r => !TenantRoleMatrix.ReadOnlyNonGets.Contains(r.Name!))
            .Select(r => $"{r.Method} {r.Pattern} ({r.Name})");
        weak.Should().BeEmpty("a Viewer is read-only: a mutating verb below Member must be listed in TenantRoleMatrix.ReadOnlyNonGets on purpose");

        TenantRoleMatrix.ReadOnlyNonGets.Should().OnlyContain(n => TenantRoleMatrix.Required[n] == TenantRole.Viewer);
    }

    [Theory]
    [InlineData("ExportMyData", "Owner")]
    [InlineData("DeleteMyData", "Owner")]
    [InlineData("CancelAccountDeletion", "Owner")]
    [InlineData("BillingCheckout", "Owner")]
    [InlineData("BillingPortal", "Owner")]
    [InlineData("ChangeLoginRole", "Owner")]
    [InlineData("TransferOwnership", "Owner")]
    [InlineData("UnlinkLogin", "Owner")]
    [InlineData("CreateIntegration", "Admin")]
    [InlineData("SaveSetupStep", "Admin")]
    [InlineData("SetCategoryRule", "Admin")]
    [InlineData("CreateLinkCode", "Admin")]
    [InlineData("CreateTransaction", "Member")]
    [InlineData("ListTransactions", "Viewer")]
    [InlineData("GetLinkOptions", "Viewer")]
    [InlineData("ConnectSimpleFin", "Member")]
    [InlineData("BillingStatus", "Viewer")]
    [InlineData("GetAccountDeletion", "Viewer")]
    [InlineData("RedeemLinkCode", "Viewer")]
    public void Sensitive_endpoints_have_the_expected_role(string endpoint, string expected) =>
        TenantRoleMatrix.RequiredFor(endpoint).Should().Be(Enum.Parse<TenantRole>(expected));

    [Theory]
    [InlineData("ListPlugins")]
    [InlineData("PluginStatus")]
    [InlineData("SetupPlugin")]
    [InlineData("TestPlugin")]
    [InlineData("DisconnectPlugin")]
    public void Plugin_endpoints_need_the_same_role_as_QuickBooks_setup(string endpoint) =>
        TenantRoleMatrix.RequiredFor(endpoint).Should().Be(TenantRoleMatrix.RequiredFor("SetupQuickBooks"));

    [Theory]
    [InlineData("RequestPluginHost")]
    [InlineData("MyPluginHosts")]
    public void Plugin_host_submissions_need_the_plugin_setup_role(string endpoint) =>
        TenantRoleMatrix.RequiredFor(endpoint).Should().Be(TenantRoleMatrix.RequiredFor("SetupPlugin"));

    [Theory]
    [InlineData("PendingPluginHosts")]
    [InlineData("DecidePluginHost")]
    public void Plugin_host_decisions_need_the_whole_installation_operator_role(string endpoint) =>
        TenantRoleMatrix.RequiredFor(endpoint).Should().Be(TenantRole.Owner).And.Be(TenantRoleMatrix.RequiredFor("OffboardTenant"));

    [Fact]
    public void Unknown_and_unnamed_endpoints_default_to_Owner_and_the_login_free_route_is_exempt()
    {
        TenantRoleMatrix.RequiredFor("SomethingNew").Should().Be(TenantRole.Owner);
        TenantRoleMatrix.RequiredFor(null).Should().Be(TenantRole.Owner);
        TenantRoleMatrix.RequiredFor("ResolveUser").Should().BeNull();
        TenantRoleMatrix.RequiredFor("ListLinkedLogins").Should().BeNull("session revalidation must keep getting the definite list even for an unlinked login");
    }

    [Fact]
    public async Task The_role_requirement_is_part_of_the_default_fallback_and_household_policies_and_no_other_policy_is_in_use()
    {
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var policies = new List<AuthorizationPolicy?>
        {
            await provider.GetDefaultPolicyAsync(),
            await provider.GetFallbackPolicyAsync(),
            await provider.GetPolicyAsync(HouseholdPolicy.Name),
        };
        policies.Should().OnlyContain(p => p!.Requirements.OfType<TenantRoleRequirement>().Any());

        Routes().SelectMany(r => r.Policies).Where(p => p is not null).Distinct()
            .Should().BeSubsetOf([HouseholdPolicy.Name], "a policy that is not covered above would skip the role check");
    }
}
