using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Infrastructure.QuickBooks;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>Resolves the secret-sealing purpose for a provider connection from its plugin descriptor.</summary>
internal static class PluginSecretPurpose
{
    /// <summary>Registry holding the built-in plugins; used when no registry is injected (tooling, tests).</summary>
    public static IPluginRegistry Default { get; } = new PluginRegistry([new QuickBooksPlugin()]);

    /// <summary>The matching descriptor's <see cref="PluginDescriptor.SecretPurpose"/>, else <paramref name="fallback"/>.</summary>
    public static string For(IPluginRegistry registry, string providerName, string fallback) =>
        registry.ByProvider(providerName)?.SecretPurpose ?? fallback;
}
