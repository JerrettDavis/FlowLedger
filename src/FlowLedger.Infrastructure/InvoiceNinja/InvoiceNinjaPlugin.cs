using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Infrastructure.InvoiceNinja;

/// <summary>Descriptor-only plugin for Invoice Ninja (the per-tenant side is the scoped, keyed <see cref="InvoiceNinjaConnection"/>).</summary>
internal sealed class InvoiceNinjaPlugin : IIntegrationPlugin
{
    public const string Id = "invoice-ninja";

    /// <summary>The descriptor, also used where no DI exists (the secret re-encryption tooling).</summary>
    public static readonly PluginDescriptor Definition = new(
        Id, "Invoice Ninja", PluginAuthKind.ApiToken, PluginCapabilities.None,
        "InvoiceNinja-", "invoice-ninja", ["https://invoicing.co"], true);

    public PluginDescriptor Descriptor => Definition;
}
