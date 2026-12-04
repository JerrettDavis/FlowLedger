using FlowLedger.Identity;
using FluentAssertions;

namespace FlowLedger.Web.Tests.Auth;

/// <summary>#313: the optional blocked-email-domain policy (<c>Signup:BlockedEmailDomains</c>), meant for disposable-mail providers. Off when the list is empty.</summary>
public sealed class SignupDomainPolicyTests
{
    [Theory]
    [InlineData("a@mailinator.com", true)]
    [InlineData("A@MAILINATOR.COM", true)]
    [InlineData("a@sub.mailinator.com", true)]
    [InlineData("a@notmailinator.com", false)]
    [InlineData("a@mailinator.com.evil.org", false)]
    [InlineData("a@gmail.com", false)]
    [InlineData("no-at-sign", false)]
    [InlineData("", false)]
    public void Blocked_domains_match_the_domain_and_its_subdomains_only(string email, bool blocked) =>
        new SignupOptions { BlockedEmailDomains = ["@mailinator.com", " "] }.IsBlockedDomain(email).Should().Be(blocked);

    [Fact]
    public void An_empty_list_blocks_nothing() =>
        new SignupOptions().IsBlockedDomain("a@mailinator.com").Should().BeFalse();

    [Fact]
    public async Task A_blocked_domain_gets_the_normal_answer_but_no_account_and_no_email()
    {
        var cfg = SignupTestHost.Config("Open", false, ("Signup:BlockedEmailDomains:0", "mailinator.com"));
        await using var host = await SignupTestHost.StartAsync(cfg);
        var browser = host.Browser();

        var (blocked, blockedBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "bot@mailinator.com" });
        var (allowed, allowedBody) = await browser.PostFormAsync("/auth/register", "/auth/register", new() { ["email"] = "person@example.com" });

        blocked.StatusCode.Should().Be(allowed.StatusCode);
        blockedBody.Should().Be(allowedBody);
        host.Email.Confirmations.Should().ContainSingle().Which.To.Should().Be("person@example.com");
    }
}
