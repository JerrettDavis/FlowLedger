using FlowLedger.Api.Tenancy;
using FluentAssertions;

namespace FlowLedger.Api.Tests.Security;

/// <summary>#353: the acting-login MAC. The golden literal is also asserted by FlowLedger.Web.Tests (TenantAssertionSignerTests), so the two sides cannot drift.</summary>
public sealed class LoginAssertionTests
{
    private const string Key = "test-signing-key";
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Login = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string TenantSig = "v2.1795003200.000102030405060708090a0b0c0d0e0f.61d03c130037c0e18e14b229d0309d627b5adb740ea27982f29fd8c1a4d824e0";
    private const string Golden = "1514ca459b76bbe9d1ba0e923334e7df7770a57ffe3d70d06fe0353350b2453a";

    [Fact]
    public void Matches_the_golden_vector() =>
        TenantAssertion.SignLogin(Key, Tenant, Login, TenantSig, "post", "/api/accounts").Should().Be(Golden);

    [Fact]
    public void Verifies_only_the_exact_tenant_login_signature_method_and_path()
    {
        TenantAssertion.VerifyLogin(Key, Tenant, Login, TenantSig, Golden.ToUpperInvariant(), "POST", "/api/accounts").Should().BeTrue();
        TenantAssertion.VerifyLogin(Key, Tenant, Login, TenantSig, Golden, "PUT", "/api/accounts").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Tenant, Login, TenantSig, Golden, "POST", "/api/budgets").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Tenant, Guid.NewGuid(), TenantSig, Golden, "POST", "/api/accounts").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Guid.NewGuid(), Login, TenantSig, Golden, "POST", "/api/accounts").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Tenant, Login, TenantSig + "0", Golden, "POST", "/api/accounts").Should().BeFalse("the MAC is bound to this request's tenant signature");
        TenantAssertion.VerifyLogin("other-key", Tenant, Login, TenantSig, Golden, "POST", "/api/accounts").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Tenant, Login, TenantSig, null, "POST", "/api/accounts").Should().BeFalse();
        TenantAssertion.VerifyLogin(Key, Tenant, Login, null, Golden, "POST", "/api/accounts").Should().BeFalse();
    }
}
