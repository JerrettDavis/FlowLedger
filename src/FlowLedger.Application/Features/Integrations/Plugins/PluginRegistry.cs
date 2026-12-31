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

            _all.Add(d);
        }
    }

    public IReadOnlyList<PluginDescriptor> All => _all;

    public PluginDescriptor? Find(string id) =>
        _byId.TryGetValue(id, out var p) ? p.Descriptor : null;

    public IPluginConnection? Connection(string id, IServiceProvider scoped) =>
        _byId.TryGetValue(id, out var p) ? scoped.GetKeyedService<IPluginConnection>(p.Descriptor.Id) : null;

    public PluginDescriptor? ByProvider(string providerName) =>
        _all.FirstOrDefault(d => providerName.StartsWith(d.ProviderPrefix, StringComparison.OrdinalIgnoreCase));
}
