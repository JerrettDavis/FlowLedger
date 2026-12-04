using System.Net;
using System.Text.RegularExpressions;
using FlowLedger.Web.Auth;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>#316: Privacy / Terms are operator-editable TEMPLATES, anonymous, and exist (and are linked) only when sign-up is available.</summary>
public sealed class LegalPagesTests
{
    [Fact]
    public async Task A_default_closed_install_has_no_legal_routes_and_no_links()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true));

        host.Services.GetRequiredService<LegalLinks>().Enabled.Should().BeFalse();
        host.RoutePatterns.Should().NotContain(p => p.StartsWith("/legal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Oidc_with_an_invite_only_mode_and_no_allowlist_cannot_sign_anyone_up_so_nothing_is_shown()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true, ("Auth:SignUp:Mode", "InviteOnly")));

        host.Services.GetRequiredService<LegalLinks>().Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Open_oidc_sign_up_alone_enables_the_legal_pages()
    {
        // No FlowLedger sign-up pages here (Signup:Mode closed), but strangers can still create tenants, so the pages must exist for the footer link.
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true, ("Auth:SignUp:Mode", "Open")));

        host.Services.GetRequiredService<LegalLinks>().Enabled.Should().BeTrue();
        (await host.RawClient().GetAsync("/legal/terms")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_template_is_anonymous_marked_as_a_template_and_carries_operator_placeholders()
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open"));

        foreach (var (path, title) in new[] { ("/legal/privacy", "Privacy Policy"), ("/legal/terms", "Terms of Service") })
        {
            var response = await host.RawClient().GetAsync(path);
            var html = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, "no sign-in is required to read the policy before signing up");
            html.Should().Contain("Template - not legal advice").And.Contain("[OPERATOR:");
            html.Should().Contain("<html lang=\"en\">");
            Regex.Matches(html, "<h1>").Should().HaveCount(1);
            Regex.Matches(html, "<main").Should().HaveCount(1);
            html.Should().Contain($"<h1>{title}</h1>").And.Contain("<h2>");
        }
    }

    [Fact]
    public async Task Operator_name_contact_and_custom_text_are_html_encoded_and_replace_the_template()
    {
        var cfg = SignupTestHost.Config("Open", oidc: false,
            ("Legal:OperatorName", "Acme <b>Ltd</b>"),
            ("Legal:ContactEmail", "privacy@example.test"),
            ("Legal:PrivacyText", "We keep <script>alert(1)</script> nothing.\n\nSecond paragraph."));
        await using var host = await SignupTestHost.StartAsync(cfg);

        var privacy = await (await host.RawClient().GetAsync("/legal/privacy")).Content.ReadAsStringAsync();
        var terms = await (await host.RawClient().GetAsync("/legal/terms")).Content.ReadAsStringAsync();

        privacy.Should().NotContain("<script>alert").And.Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
        privacy.Should().Contain("<p>Second paragraph.</p>").And.NotContain("Template - not legal advice", "operator text replaces the template and its warning");
        terms.Should().Contain("Acme &lt;b&gt;Ltd&lt;/b&gt;").And.Contain("privacy@example.test").And.Contain("Template - not legal advice");
    }

    [Theory]
    [InlineData("https://legal.example.test/privacy", "https://legal.example.test/privacy")]
    [InlineData("javascript:alert(1)", "/legal/privacy")]
    [InlineData("/relative/path", "/legal/privacy")]
    [InlineData("", "/legal/privacy")]
    public async Task An_operator_url_is_used_only_when_it_is_an_absolute_http_url(string configured, string expected)
    {
        await using var host = await SignupTestHost.StartAsync(SignupTestHost.Config("Open", oidc: false, ("Legal:PrivacyUrl", configured)));

        host.Services.GetRequiredService<LegalLinks>().PrivacyHref.Should().Be(expected);
    }

    [Fact]
    public async Task Sign_in_and_register_pages_link_the_legal_pages_only_when_sign_up_is_open()
    {
        await using var open = await SignupTestHost.StartAsync(SignupTestHost.Config("Open", oidc: false, ("Legal:TermsUrl", "https://legal.example.test/tos")));
        var browser = open.Browser();

        var (_, login) = await browser.GetAsync("/auth/login");
        var (_, register) = await browser.GetAsync("/auth/register");

        foreach (var page in new[] { login, register })
        {
            page.Should().Contain("href=\"https://legal.example.test/tos\"").And.Contain("href=\"/legal/privacy\"");
        }

        // A closed install (OIDC only) serves no FlowLedger sign-in page at all, so there is nothing to link from and no legal route.
        await using var closed = await SignupTestHost.StartAsync(SignupTestHost.Config("Closed", oidc: true));
        closed.RoutePatterns.Should().NotContain(p => p.StartsWith("/auth/register", StringComparison.Ordinal) || p.StartsWith("/legal", StringComparison.Ordinal));
    }
}
