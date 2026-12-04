using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Features.Users;
using FlowLedger.SharedKernel;
using Microsoft.AspNetCore.Authorization;

namespace FlowLedger.Api.Auth;

/// <summary>
/// Tenant roles as an authorization requirement (#353). It is part of the default, fallback and Household policies, so every endpoint is
/// checked without each one repeating itself; the role an endpoint needs comes from <see cref="TenantRoleMatrix"/>, keyed by endpoint name.
/// With <c>Tenancy:Roles:Enabled</c> off the requirement always succeeds (behaviour as before roles existed).
/// </summary>
internal sealed class TenantRoleRequirement : IAuthorizationRequirement
{
    public static readonly TenantRoleRequirement Instance = new();
}

/// <summary>
/// The login acting on this request and its role, resolved lazily and at most once per request. With roles off the actor is treated as an
/// Owner (nothing is restricted); with roles on, a request that does not name a login of this tenant has no role and is refused.
/// </summary>
internal sealed class TenantRoleAccessor(IHttpContextAccessor accessor, TenantRolesOptions options, IServiceProvider services)
{
    private const string ItemKey = "FlowLedger.TenantRole.Actor";

    public bool Enabled => options.Enabled;

    /// <summary>The acting login's id (signed by the Web app when a signing key is configured), or null.</summary>
    public Guid? LoginId => !options.Enabled || accessor.HttpContext is null
        ? null
        : services.GetRequiredService<IActingLogin>().LoginFor(services.GetRequiredService<ITenantContext>().TenantId);

    /// <summary>The acting login's role in the current tenant; null when no login is named or it does not belong to this tenant.</summary>
    public async ValueTask<TenantRole?> CurrentRoleAsync(CancellationToken ct = default)
    {
        if (!options.Enabled)
        {
            return TenantRole.Owner;
        }

        var http = accessor.HttpContext;
        if (http is not null && http.Items.TryGetValue(ItemKey, out var cached) && cached is TenantRole known)
        {
            return known;
        }

        if (LoginId is not { } login)
        {
            return null;
        }

        var role = await services.GetRequiredService<ITenantRoleDirectory>().GetRoleAsync(services.GetRequiredService<ITenantContext>().TenantId, login, ct);
        if (role is { } r && http is not null)
        {
            http.Items[ItemKey] = r;
        }

        return role;
    }
}

/// <summary>Resolves its services only when evaluated (the framework builds every handler for every request, including anonymous probes).</summary>
internal sealed class TenantRoleHandler(IServiceProvider services) : AuthorizationHandler<TenantRoleRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TenantRoleRequirement requirement)
    {
        var roles = services.GetRequiredService<TenantRoleAccessor>();
        if (!roles.Enabled)
        {
            context.Succeed(requirement);
            return;
        }

        var http = context.Resource as HttpContext ?? services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (http?.GetEndpoint() is null)
        {
            context.Succeed(requirement); // no route matched: nothing to protect, the pipeline answers 404
            return;
        }

        var name = http.GetEndpoint()!.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
        if (TenantRoleMatrix.RequiredFor(name) is not { } required)
        {
            context.Succeed(requirement); // declared as carrying no login (see TenantRoleMatrix.NoLogin)
            return;
        }

        if (await roles.CurrentRoleAsync(http.RequestAborted) is { } actual && actual.AtLeast(required))
        {
            context.Succeed(requirement);
        }
    }
}
