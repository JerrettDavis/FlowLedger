using FluentAssertions;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Api.Tests;

public sealed class DeploymentModeTests
{
    [Theory]
    [InlineData(null, null, null, true, false)]
    [InlineData("false", "false", null, true, false)]
    [InlineData("TRUE", null, "configured", true, false)]
    [InlineData(null, null, "configured", false, true)]
    [InlineData("other", "TRUE", null, false, false)]
    [InlineData("false", "true", "configured", false, true)]
    public void Resolves_mode_before_services_bind(string? foss, string? saas, string? key, bool expectedFoss, bool paid)
    {
        var builder = Host.CreateApplicationBuilder();
        var config = builder.Configuration;
        config["FOSS_MODE"] = foss;
        config["SAAS_MODE"] = saas;
        config["Billing:Stripe:SecretKey"] = key;
        config["Billing:ProviderConfigured"] = null;
        config["Billing:Mode"] = "Enabled";
        builder.AddServiceDefaults();
        config["FOSS_MODE"].Should().Be(expectedFoss.ToString());
        config["Billing:Mode"].Should().Be(paid ? "Enabled" : "Disabled");
    }

    [Fact]
    public void Rejects_conflicting_flags()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["FOSS_MODE"] = "true";
        builder.Configuration["SAAS_MODE"] = "TRUE";
        Action configure = () => builder.AddServiceDefaults();
        configure.Should().Throw<InvalidOperationException>().WithMessage("*FOSS_MODE*SAAS_MODE*");
    }
}
