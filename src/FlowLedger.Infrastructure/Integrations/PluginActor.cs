using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Infrastructure.Integrations;

/// <summary>The default where no request names a login (worker, tooling): never the household owner, so the local-network exception fails closed. The API replaces it.</summary>
internal sealed class NoHouseholdOwnerPluginActor : IPluginActor
{
    public ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct) => ValueTask.FromResult(false);

    public Guid? LoginId => null;
}
