using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Abstractions;
using FlowLedger.Application.Features.Integrations.Plugins;
using FlowLedger.Application.Features.Users;
using FlowLedger.SharedKernel;

namespace FlowLedger.Api.Auth;

/// <summary>
/// The household owner, for the plugin host gate's local-network exception: the household tenant (the check behind <see cref="HouseholdPolicy"/>)
/// AND the acting login's role there is Owner (<see cref="TenantRoleAccessor"/>; with roles off every login is an Owner, as before roles existed).
/// Any other tenant, including every hosted one, is never the household owner. <see cref="LoginId"/> is the acting login the Web app names in
/// <c>X-Login-Id</c> (<see cref="IActingLogin"/>: signature-checked when a tenant signing key is configured), read whether or not roles are on,
/// the same way the SimpleFIN per-login routes read it.
/// </summary>
internal sealed class HouseholdOwnerPluginActor(IHouseholdTenantAccess household, TenantRoleAccessor roles, IActingLogin login, ITenantContext tenant) : IPluginActor
{
    public async ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct) =>
        household.IsHouseholdTenant && await roles.CurrentRoleAsync(ct) == TenantRole.Owner;

    public Guid? LoginId => login.LoginFor(tenant.TenantId);
}
