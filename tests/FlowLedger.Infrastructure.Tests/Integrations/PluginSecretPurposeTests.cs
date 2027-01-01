using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.Integrations;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public void Default_registry_keeps_invoice_ninja_purpose() =>
        PluginSecretPurpose.For(PluginSecretPurpose.Default, $"InvoiceNinja-{Guid.NewGuid():N}", "fallback").Should().Be("invoice-ninja");

    /// <summary>
    /// The re-encryption tooling has no DI and uses <see cref="PluginSecretPurpose.Default"/>: a shipped plugin missing from it would have its
    /// secrets resealed under the wrong purpose. Every concrete plugin in Infrastructure must be in it, with the same descriptor.
    /// </summary>
    [Fact]
    public void Default_registry_contains_every_shipped_plugin()
    {
        var shipped = typeof(PluginSecretPurpose).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IIntegrationPlugin).IsAssignableFrom(t))
            .Select(t => ((IIntegrationPlugin)Activator.CreateInstance(t)!).Descriptor)
            .ToList();

        shipped.Select(d => d.Id).Should().Contain(["quickbooks", "invoice-ninja"]);
        PluginSecretPurpose.Default.All.Should().BeEquivalentTo(shipped);
    }

    /// <summary>
    /// The shipped descriptors, in the built-in registry and in the one the host builds from DI, never overlap: no prefix starts another
    /// (case-insensitively), so a provider name always resolves to one plugin and one secret purpose whatever the registration order.
    /// </summary>
    [Fact]
    public void Shipped_provider_prefixes_never_overlap_in_the_default_or_the_DI_registry()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:flowledger"] = "Host=localhost;Database=unused",
        }).Build();
        // The connector wiring the host runs (private): it registers QuickBooks, Invoice Ninja and the registry itself.
        typeof(DependencyInjection).GetMethod("AddConnectors", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [services, config]);
        using var provider = services.BuildServiceProvider();
        var fromDi = provider.GetRequiredService<IPluginRegistry>();

        foreach (var registry in new[] { PluginSecretPurpose.Default, fromDi })
        {
            var prefixes = registry.All.Select(d => d.ProviderPrefix).ToList();
            prefixes.Should().Contain(["QuickBooks-", "InvoiceNinja-"]);
            foreach (var a in prefixes)
            {
                prefixes.Where(b => !ReferenceEquals(a, b) && b.StartsWith(a, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty($"'{a}' must not be a prefix of another plugin's prefix");
            }
        }
    }
}
