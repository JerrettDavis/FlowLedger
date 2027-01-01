namespace FlowLedger.Application.Features.Integrations.Plugins;

/// <summary>
/// Who is acting on a plugin connection, as far as the host gate cares. <see cref="IsHouseholdOwnerAsync"/> is true only for the household
/// tenant AND a login with the Owner role there (the same tenant check as the Household policy, plus the role from the tenant role matrix);
/// it is what unlocks the gate's self-hosted local-network exception. Hosts without a request (the worker, tests) get a default that is always
/// false, so the exception fails closed.
/// </summary>
internal interface IPluginActor
{
    ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct);
}
