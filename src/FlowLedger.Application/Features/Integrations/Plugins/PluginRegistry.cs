using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Application.Features.Integrations.Plugins;

internal interface IPluginRegistry
{
    IReadOnlyList<PluginDescriptor> All { get; }
    PluginDescriptor? Find(string id);
    /// <summary>The scoped connection for a known plugin, or null for an unknown id or a descriptor-only plugin.</summary>
    IPluginConnection? Connection(string id, IServiceProvider scoped);
    PluginDescriptor? ByProvider(string providerName);
}

internal sealed class PluginRegistry : IPluginRegistry
{
    private readonly Dictionary<string, IIntegrationPlugin> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PluginDescriptor> _all = [];

    /// <summary>
    /// Registers the plugins. Ids must be unique, and no provider prefix may be a (case-insensitive) prefix of another, identical ones included:
    /// otherwise a provider name such as <c>Books-Archive-&lt;id&gt;</c> would match both <c>Books-</c> and <c>Books-Archive-</c>, and which plugin
    /// (and so which secret purpose for re-keying and re-encryption) it belongs to would depend on registration order.
    /// </summary>
    public PluginRegistry(IEnumerable<IIntegrationPlugin> plugins)
    {
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in plugins)
        {
            var d = plugin.Descriptor;
            if (!_byId.TryAdd(d.Id, plugin))
            {
                throw new InvalidOperationException($"Duplicate plugin id '{d.Id}'.");
            }

            if (!prefixes.Add(d.ProviderPrefix))
            {
                throw new InvalidOperationException($"Duplicate plugin provider prefix '{d.ProviderPrefix}'.");
            }

            if (_all.FirstOrDefault(o => o.ProviderPrefix.StartsWith(d.ProviderPrefix, StringComparison.OrdinalIgnoreCase)
                    || d.ProviderPrefix.StartsWith(o.ProviderPrefix, StringComparison.OrdinalIgnoreCase)) is { } other)
            {
                throw new InvalidOperationException(
                    $"Plugin provider prefixes '{other.ProviderPrefix}' ({other.Id}) and '{d.ProviderPrefix}' ({d.Id}) overlap: one starts the other.");
            }

            _all.Add(d);
        }
    }

    public IReadOnlyList<PluginDescriptor> All => _all;

    public PluginDescriptor? Find(string id) =>
        _byId.TryGetValue(id, out var p) ? p.Descriptor : null;

    public IPluginConnection? Connection(string id, IServiceProvider scoped) =>
        _byId.TryGetValue(id, out var p) ? scoped.GetKeyedService<IPluginConnection>(p.Descriptor.Id) : null;

    /// <summary>The plugin whose prefix starts the provider name. Prefixes never overlap (see the constructor), so at most one matches, in any order.</summary>
    public PluginDescriptor? ByProvider(string providerName) =>
        _all.SingleOrDefault(d => providerName.StartsWith(d.ProviderPrefix, StringComparison.OrdinalIgnoreCase));
}
