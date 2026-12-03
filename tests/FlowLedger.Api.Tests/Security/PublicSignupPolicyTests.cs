using FlowLedger.Api.Auth;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace FlowLedger.Api.Tests.Security;

/// <summary>ADR 0022: the API's own tenant-creation gate when FlowLedger's sign-up (<c>Signup:Mode</c>) is on. Pure policy, no host.</summary>
public sealed class PublicSignupPolicyTests
{
    private static SignUpPolicy Policy(params (string Key, string Value)[] pairs) =>
        SignUpPolicy.From(new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build());

    [Fact]
    public void Closed_keeps_the_pre_adr_0022_decisions()
    {
        // No OIDC told to the API: nothing enforced here (legacy).
        Policy().AllowsNewTenant("a@b.com", true).Should().BeTrue();

        // OIDC on, default InviteOnly, no allowlist: nobody new.
        var oidc = new[] { ("Auth:Oidc:Authority", "https://idp/"), ("Auth:Oidc:ClientId", "x") };
        Policy(oidc).AllowsNewTenant("a@b.com", true).Should().BeFalse();
    }

    [Fact]
    public void Open_admits_everyone()
    {
        Policy(("Signup:Mode", "Open"), ("Auth:Oidc:Authority", "https://idp/"), ("Auth:Oidc:ClientId", "x"))
            .AllowsNewTenant(null, false).Should().BeTrue();
    }

    [Fact]
    public void Invite_does_not_admit_everyone_it_enforces_the_list_against_the_verified_email()
    {
        var policy = Policy(("Signup:Mode", "Invite"), ("Signup:AllowedEmails:0", "friend@example.com"), ("Signup:AllowedEmailDomains:0", "@family.org"));

        policy.AllowsNewTenant("friend@example.com", true).Should().BeTrue();
        policy.AllowsNewTenant("FRIEND@example.com", true).Should().BeTrue();
        policy.AllowsNewTenant("kid@family.org", true).Should().BeTrue();
        policy.AllowsNewTenant("friend@example.com", false).Should().BeFalse("an unverified email proves nothing");
        policy.AllowsNewTenant("stranger@example.com", true).Should().BeFalse();
        policy.AllowsNewTenant("kid@evil.family.org", true).Should().BeFalse();
        policy.AllowsNewTenant(null, true).Should().BeFalse();
    }

    [Fact]
    public void Invite_with_no_list_admits_nobody_even_without_oidc()
    {
        Policy(("Signup:Mode", "Invite")).AllowsNewTenant("a@b.com", true).Should().BeFalse();
    }

    [Fact]
    public void Invite_leaves_the_oidc_modes_own_admission_rules_in_place()
    {
        // The OIDC provider runs Open (explicit): its logins are still admitted, whatever the invite list says.
        Policy(("Signup:Mode", "Invite"), ("Auth:Oidc:Authority", "https://idp/"), ("Auth:Oidc:ClientId", "x"), ("Auth:SignUp:Mode", "Open"))
            .AllowsNewTenant("anyone@idp.example", true).Should().BeTrue();
    }

    [Fact]
    public void Open_signup_blocks_billable_provisioning_until_explicitly_allowed()
    {
        Policy(("Signup:Mode", "Open")).BlocksUninvitedBillableProvisioning.Should().BeTrue();
        Policy(("Signup:Mode", "Open"), (SignUpPolicy.AllowOpenSignupBillableKey, "true")).BlocksUninvitedBillableProvisioning.Should().BeFalse();
        Policy(("Signup:Mode", "Invite")).BlocksUninvitedBillableProvisioning.Should().BeFalse();
    }
}
