namespace FlowLedger.Application.Features.Integrations.Plugins;

/// <summary>
/// Who is acting on a plugin connection. <see cref="IsHouseholdOwnerAsync"/> is true only for the household tenant AND a login with the Owner
/// role there (the same tenant check as the Household policy, plus the role from the tenant role matrix); it is what unlocks the gate's
/// self-hosted local-network exception. <see cref="LoginId"/> is the verified acting login (the API's <c>X-Login-Id</c>, signed when a tenant
/// signing key is configured) that keys a per-login connection. Hosts without a request (the worker, tests) get a default that is never the
/// household owner and names no login, so the exception fails closed.
/// </summary>
internal interface IPluginActor
{
    ValueTask<bool> IsHouseholdOwnerAsync(CancellationToken ct);

    /// <summary>The verified login acting on this request, or null when the request names none (or its signature does not verify).</summary>
    Guid? LoginId { get; }
}
