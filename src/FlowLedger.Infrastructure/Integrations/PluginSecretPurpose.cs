using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.InvoiceNinja;
using FlowLedger.Infrastructure.QuickBooks;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>Resolves the secret-sealing purpose for a provider connection from its plugin descriptor.</summary>
internal static class PluginSecretPurpose
{
    /// <summary>
    /// Registry holding the built-in plugins; used when no registry is injected (the secret re-encryption and re-key tooling, tests). Every shipped
    /// plugin must be listed here (<c>PluginSecretPurposeTests.Default_registry_contains_every_shipped_plugin</c>), or its secrets would be resealed
    /// under the wrong purpose.
    /// </summary>
    public static IPluginRegistry Default { get; } = new PluginRegistry([new QuickBooksPlugin(), new InvoiceNinjaPlugin()]);

    /// <summary>The matching descriptor's <see cref="PluginDescriptor.SecretPurpose"/>, else <paramref name="fallback"/>.</summary>
    public static string For(IPluginRegistry registry, string providerName, string fallback) =>
        registry.ByProvider(providerName)?.SecretPurpose ?? fallback;
}
