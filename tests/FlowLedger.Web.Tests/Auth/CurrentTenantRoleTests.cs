using System.Net;
using System.Security.Claims;
using System.Text;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>#353: the UI only hides what the API's role check would refuse; with roles off, or when the API cannot answer, nothing is hidden.</summary>
public sealed class CurrentTenantRoleTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class FixedAuth : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthSetup.UserClaim, Me.ToString())], "test"))));
    }

    private sealed class CountingHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static (CurrentTenantRole Role, CountingHandler Handler) Build(bool enabled, HttpStatusCode status, string json)
    {
        var handler = new CountingHandler(status, json);
        var api = new FlowLedgerApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FlowLedgerApiClient>.Instance);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [CurrentTenantRole.EnabledKey] = enabled ? "true" : "false" }).Build();
        return (new CurrentTenantRole(config, new FixedAuth(), api), handler);
    }

    private static string Logins(string role) =>
        $$"""[{"userId":"{{Me}}","issuer":"i","subject":"s","email":null,"displayName":null,"lastLoginUtc":"2026-12-04T00:00:00Z","role":"{{role}}"}]""";

    [Fact]
    public async Task Roles_off_means_owner_without_calling_the_api()
    {
        var (role, handler) = Build(false, HttpStatusCode.OK, Logins("viewer"));
        (await role.GetAsync()).Should().Be("owner");
        handler.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("viewer", false, false)]
    [InlineData("member", false, false)]
    [InlineData("admin", true, false)]
    [InlineData("owner", true, true)]
    public async Task Roles_on_reads_the_role_of_the_signed_in_login_once(string actual, bool admin, bool owner)
    {
        var (role, handler) = Build(true, HttpStatusCode.OK, Logins(actual));
        (await role.AtLeastAsync("admin")).Should().Be(admin);
        (await role.AtLeastAsync("owner")).Should().Be(owner);
        (await role.AtLeastAsync("viewer")).Should().BeTrue();
        handler.Calls.Should().Be(1, "the role is cached for the circuit");
    }

    [Fact]
    public async Task An_api_that_cannot_answer_leaves_the_ui_unrestricted() =>
        (await Build(true, HttpStatusCode.InternalServerError, "{}").Role.GetAsync()).Should().Be("owner");

    [Fact]
    public void Rank_orders_the_roles() =>
        new[] { "viewer", "member", "admin", "owner" }.Select(CurrentTenantRole.Rank).Should().BeInAscendingOrder();
}
