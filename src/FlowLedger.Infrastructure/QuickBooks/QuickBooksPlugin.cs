using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Infrastructure.QuickBooks;

/// <summary>Descriptor-only plugin for QuickBooks Online (the connection itself stays in <see cref="QuickBooksConnection"/>).</summary>
internal sealed class QuickBooksPlugin : IIntegrationPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        "quickbooks", "QuickBooks Online", PluginAuthKind.OAuth2,
        PluginCapabilities.ImportTransactions | PluginCapabilities.ExportTransactions,
        "QuickBooks-", QuickBooksConnection.Purpose, [], false);
}
