using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Auth;
using FlowLedger.Web.Components.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>The dashboard's onboarding prompt for the operator (#312): only the household owner, only while required setup steps remain, never an error.</summary>
public sealed class SetupChecklistCardTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private const string Overview = """
        {"steps":[{"id":"public-base-url","title":"Public address","group":"Foundation","status":"Verified"},{"id":"keys","title":"Encryption and directory keys","group":"Foundation","status":"NotStarted"}],
         "verifiedCount":1,"totalCount":3,"nextStepId":"keys","canStoreSecrets":true,"restartRequired":false,"publicBaseUrl":null,"gates":[]}
        """;

    private Handler Render(HttpStatusCode status, string body, bool household, bool oidcRegistered, out IRenderedComponent<CascadingAuthenticationState> cut)
    {
        var handler = new Handler(status, body);
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        if (oidcRegistered)
        {
            Services.AddSingleton(new OidcOptions { Authority = "https://idp.test/", ClientId = "fl" });
        }

        var auth = this.AddAuthorization();
        auth.SetAuthorized("operator");
        if (household)
        {
            auth.SetClaims(new System.Security.Claims.Claim(HouseholdAccess.Claim, "true"));
        }

        JSInterop.Mode = JSRuntimeMode.Loose;
        cut = Render<CascadingAuthenticationState>(p => p.AddChildContent<SetupChecklistCard>());
        return handler;
    }

    [Fact]
    public void The_household_owner_with_unfinished_steps_sees_progress_the_next_step_and_a_link_to_setup()
    {
        Render(HttpStatusCode.OK, Overview, household: true, oidcRegistered: true, out var cut);

        cut.WaitForAssertion(() => cut.Find("[aria-label='Installation setup']"));
        cut.Markup.Should().Contain("1 of 3 required setup steps are verified").And.Contain("next is Encryption and directory keys");
        cut.Find("[aria-label='Installation setup'] a").GetAttribute("href").Should().Be("setup");
    }

    [Fact]
    public void Someone_who_is_not_the_household_owner_sees_nothing_and_the_api_is_not_called()
    {
        var handler = Render(HttpStatusCode.OK, Overview, household: false, oidcRegistered: true, out var cut);

        cut.Markup.Trim().Should().BeEmpty();
        handler.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 3)]
    [InlineData(HttpStatusCode.NotFound, -1)]
    [InlineData(HttpStatusCode.InternalServerError, -1)]
    public void Nothing_is_shown_when_setup_is_complete_unavailable_or_failing(HttpStatusCode status, int verified)
    {
        var body = verified < 0 ? "null" : Overview.Replace("\"verifiedCount\":1", $"\"verifiedCount\":{verified}", StringComparison.Ordinal);

        var handler = Render(status, body, household: true, oidcRegistered: true, out var cut);

        cut.WaitForState(() => handler.Calls > 0);
        cut.Markup.Should().NotContain("Installation setup");
    }

    [Fact]
    public void Nothing_is_shown_when_the_host_has_no_auth_options_registered()
    {
        var handler = Render(HttpStatusCode.OK, Overview, household: true, oidcRegistered: false, out var cut);

        cut.Markup.Trim().Should().BeEmpty();
        handler.Calls.Should().Be(0);
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
