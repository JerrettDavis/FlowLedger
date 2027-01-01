using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Application.Features.Users;

namespace FlowLedger.Api.Auth;

/// <summary>
/// The household owner, for the plugin host gate's local-network exception: the household tenant (the check behind <see cref="HouseholdPolicy"/>)
/// AND the acting login's role there is Owner (<see cref="TenantRoleAccessor"/>; with roles off every login is an Owner, as before roles existed).
/// Any other tenant, including every hosted one, is never the household owner.
/// </summary>
internal sealed class HouseholdOwnerPluginActor(IHouseholdTenantAccess household, TenantRoleAccessor roles) : IPluginActor
{
    public async ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct) =>
        household.IsHouseholdTenant && await roles.CurrentRoleAsync(ct) == TenantRole.Owner;
}
