namespace FlowLedger.Application.Features.Integrations.Plugins;

internal sealed class PluginValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}
