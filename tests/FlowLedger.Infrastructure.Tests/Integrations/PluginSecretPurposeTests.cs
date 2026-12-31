using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Integrations;

public sealed class PluginSecretPurposeTests
{
    private sealed class StubPlugin(PluginDescriptor descriptor) : IIntegrationPlugin
    {
        public PluginDescriptor Descriptor { get; } = descriptor;
    }

    private static PluginRegistry Registry() => new PluginRegistry([
        new StubPlugin(new PluginDescriptor("invoice-ninja", "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None,
            "InvoiceNinja-", "invoice-ninja", [], true))]);

    [Fact]
    public void Returns_descriptor_purpose_for_prefix() =>
        PluginSecretPurpose.For(Registry(), $"InvoiceNinja-{Guid.NewGuid():N}", "fallback").Should().Be("invoice-ninja");

    [Fact]
    public void Falls_back_for_unknown_provider() =>
        PluginSecretPurpose.For(Registry(), "SimpleFIN", "fallback").Should().Be("fallback");

    [Fact]
    public void Default_registry_keeps_quickbooks_purpose() =>
        PluginSecretPurpose.For(PluginSecretPurpose.Default, $"QuickBooks-{Guid.NewGuid():N}", "fallback").Should().Be("quickbooks-online");
}
