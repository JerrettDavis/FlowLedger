using System.Net;
using System.Security.Claims;
using FlowLedger.Web.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace FlowLedger.Web.Tests.Auth;

public sealed class LogoutTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("https://idp.invalid/logout")]
    public async Task Oidc_logout_clears_the_cookie_and_uses_the_discovered_end_session_endpoint_when_available(string? endSessionEndpoint)
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true), services =>
        {
            services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme,
                o => o.Events.OnValidatePrincipal = _ => Task.CompletedTask);
            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                    new OpenIdConnectConfiguration { EndSessionEndpoint = endSessionEndpoint }));
        });

        var cookie = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(SessionClaims.LoginSourceClaim, SessionClaims.Oidc)], CookieAuthenticationDefaults.AuthenticationScheme));
        var ticket = new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme);
        using var client = host.RawClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
        request.Headers.Add("Cookie", $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(ticket)}");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.GetValues("Set-Cookie").Should().Contain(value => value.StartsWith($"{cookie.Cookie.Name}=;", StringComparison.Ordinal));
        if (endSessionEndpoint is null)
        {
            response.Headers.Location!.OriginalString.Should().Be("/");
        }
        else
        {
            var location = response.Headers.Location!;
            location.GetLeftPart(UriPartial.Path).Should().Be(endSessionEndpoint);
            var query = QueryHelpers.ParseQuery(location.Query);
            query["post_logout_redirect_uri"].ToString().Should().Be("http://localhost/signout-callback-oidc");
            query.Should().ContainKey("state");
        }
    }
}
