using FlowLedger.Api.Auth;
using FlowLedger.Application.Features.Users;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// Identity → tenant mapping used by the web front end (a trusted backend holding the API key) after it has
/// authenticated a user through any OpenID Connect provider. Not callable without the API key.
/// </summary>
internal static class UserEndpoints
{
    internal sealed record ResolveUserRequest(string Issuer, string Subject, string? Email, string? DisplayName, bool EmailVerified = false, bool AllowProvisioning = true);

    internal static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users").WithTags("Users").RequireRateLimiting("api");

        group.MapPost("/resolve", async (ResolveUserRequest req, IUserDirectory users, IConfiguration cfg, FlowLedger.Api.Auth.SignUpPolicy signUp, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Issuer) || string.IsNullOrWhiteSpace(req.Subject))
            {
                return Results.Problem(title: "issuer and subject are required", statusCode: StatusCodes.Status400BadRequest);
            }

            // #145: an unknown login may only create a tenant when BOTH the Web app (allowlist) and the API's own sign-up policy allow it.
            ResolvedUser user;
            try
            {
                user = await users.ResolveAsync(new ExternalIdentity(req.Issuer.Trim(), req.Subject.Trim(), req.Email, req.DisplayName, req.EmailVerified,
                    req.AllowProvisioning && signUp.AllowsNewTenant(req.Email, req.EmailVerified)), ct);
            }
            catch (SignUpClosedException)
            {
                return Results.Problem(title: "Sign-up is closed for this login", statusCode: StatusCodes.Status403Forbidden);
            }

            // isHousehold: this login maps to the household (legacy) tenant, the only one allowed to see /api/data (backups, export).
            var isHousehold = user.TenantId == FlowLedger.Infrastructure.TenancySettings.Legacy(cfg).LegacyTenantId;
            return Results.Ok(new { userId = user.UserId, tenantId = user.TenantId, email = user.Email, displayName = user.DisplayName, created = user.Created, isHousehold });
        })
        .WithName("ResolveUser")
        .WithSummary("Map an authenticated external identity to its FlowLedger user and tenant (creating on first sight)");

        // ── Linked logins: several IdP accounts, one tenant ─────────────────────────────────────────────
        // #353: each login carries its role. Roles are reported even while enforcement is off (every login is then an Owner anyway).
        group.MapGet("/identities", async (FlowLedger.SharedKernel.ITenantContext tenant, ITenantRoleDirectory roles, CancellationToken ct) =>
                Results.Ok((await roles.ListLoginsAsync(tenant.TenantId, ct))
                    .Select(l => new { l.UserId, l.Issuer, l.Subject, l.Email, l.DisplayName, l.LastLoginUtc, role = l.Role.ToWire() })))
            .WithName("ListLinkedLogins").WithSummary("Logins linked to the caller's tenant, with their role");

        group.MapPost("/link-code", async (string? role, FlowLedger.SharedKernel.ITenantContext tenant, ITenantRoleDirectory roles, TenantRoleAccessor actor, CancellationToken ct) =>
            {
                // The role goes in the query string (not a body) so the audit trail, which records the route, shows what was granted.
                var granted = TenantRole.Member;
                if (role is not null && !TenantRoles.TryParse(role, out granted))
                {
                    return Results.Problem(title: "Unknown role", detail: "Use viewer, member, admin or owner.", statusCode: StatusCodes.Status400BadRequest);
                }

                // An Admin invites logins but cannot mint equals or owners; only an Owner can hand out Admin or Owner codes.
                if (await actor.CurrentRoleAsync(ct) is { } mine && mine != TenantRole.Owner && granted > TenantRole.Member)
                {
                    return Results.Problem(title: "Only an owner can invite an admin or owner", statusCode: StatusCodes.Status403Forbidden);
                }

                var c = await roles.CreateLinkCodeAsync(tenant.TenantId, granted, ct);
                return Results.Ok(new { code = c.Code, expiresUtc = c.ExpiresUtc, role = granted.ToWire() });
            })
            .WithName("CreateLinkCode").WithSummary("Single-use, 15-minute code that links another login to this tenant (optional ?role=viewer|member|admin|owner, default member)");

        group.MapPost("/link", async (RedeemLinkRequest req, IBridgeSharing sharing, Tenancy.IActingLogin login,
            FlowLedger.SharedKernel.ITenantContext tenant, IUserDirectory users, TenantRoleAccessor actor, CancellationToken ct) =>
            {
                // With roles on, a login can only redeem a code for itself (it is about to leave this tenant, so nobody else may trigger that).
                if (actor.Enabled && actor.LoginId != req.UserId)
                {
                    return Results.Problem(title: "A login can only redeem a code for itself", statusCode: StatusCodes.Status403Forbidden);
                }

                // The caller (trusted Web backend) names the signed-in login; it must belong to the tenant in the header.
                var mine = await users.ListIdentitiesAsync(tenant.TenantId, ct);
                if (mine.All(i => i.UserId != req.UserId))
                {
                    return Results.Problem(title: "login does not belong to this tenant", statusCode: StatusCodes.Status403Forbidden);
                }

                var outcome = req.Sharing is null
                    ? await users.RedeemLinkCodeAsync(req.UserId, req.Code ?? string.Empty, ct)
                    : await sharing.ApplyAsync(login.LoginFor(tenant.TenantId), req.Sharing, req.UserId, req.Code, ct);
                return outcome switch
                {
                    LinkOutcome.Linked or LinkOutcome.AlreadyLinked => Results.Ok(new { outcome = outcome.ToString() }),
                    LinkOutcome.LastOwner => Results.Problem(title: "Make another login an owner first", detail: "This login is the only owner of its account, which still has other logins.", statusCode: StatusCodes.Status409Conflict),
                    _ => Results.Problem(title: "Invalid or expired code", statusCode: StatusCodes.Status400BadRequest),
                };
            })
            .WithName("RedeemLinkCode").WithSummary("Link the signed-in login to the tenant that issued the code");

        group.MapDelete("/identities/{userId:guid}", async (Guid userId, FlowLedger.SharedKernel.ITenantContext tenant, IUserDirectory users, CancellationToken ct) =>
                await users.UnlinkAsync(tenant.TenantId, userId, ct)
                    ? Results.NoContent()
                    : Results.Problem(title: "Cannot unlink: unknown login, the only login, or the only owner of this tenant", statusCode: StatusCodes.Status409Conflict))
            .WithName("UnlinkLogin").WithSummary("Detach a login from this tenant (the last login, and the last owner, cannot be detached)");

        // #353: roles. Both routes answer 404 until Tenancy:Roles:Enabled is true. The new role is in the route so the audit trail records it.
        group.MapPut("/identities/{userId:guid}/role/{role}", async (Guid userId, string role, FlowLedger.SharedKernel.ITenantContext tenant, ITenantRoleDirectory roles, TenantRoleAccessor actor, CancellationToken ct) =>
            {
                if (!actor.Enabled)
                {
                    return Results.NotFound();
                }

                if (!TenantRoles.TryParse(role, out var parsed))
                {
                    return Results.Problem(title: "Unknown role", detail: "Use viewer, member, admin or owner.", statusCode: StatusCodes.Status400BadRequest);
                }

                return await roles.SetRoleAsync(tenant.TenantId, userId, parsed, ct) switch
                {
                    SetRoleOutcome.Changed or SetRoleOutcome.Unchanged => Results.Ok(new { userId, role = parsed.ToWire() }),
                    SetRoleOutcome.LastOwner => Results.Problem(title: "A tenant must keep at least one owner", detail: "Make another login an owner first, or transfer ownership.", statusCode: StatusCodes.Status409Conflict),
                    _ => Results.Problem(title: "Unknown login", statusCode: StatusCodes.Status404NotFound),
                };
            })
            .WithName("ChangeLoginRole").WithSummary("Set a login's role (owner only; the last owner cannot be demoted)");

        group.MapPost("/identities/{userId:guid}/make-owner", async (Guid userId, FlowLedger.SharedKernel.ITenantContext tenant, ITenantRoleDirectory roles, TenantRoleAccessor actor, CancellationToken ct) =>
            {
                if (!actor.Enabled)
                {
                    return Results.NotFound();
                }

                if (actor.LoginId is not { } me)
                {
                    return Results.Problem(title: "No acting login", statusCode: StatusCodes.Status403Forbidden);
                }

                return await roles.TransferOwnershipAsync(tenant.TenantId, me, userId, ct) switch
                {
                    TransferOutcome.Transferred => Results.Ok(new { newOwner = userId, previousOwnerRole = TenantRole.Admin.ToWire() }),
                    TransferOutcome.SameLogin => Results.Problem(title: "Pick another login to become the owner", statusCode: StatusCodes.Status400BadRequest),
                    TransferOutcome.NotOwner => Results.Problem(title: "Only an owner can transfer ownership", statusCode: StatusCodes.Status403Forbidden),
                    _ => Results.Problem(title: "Unknown login", statusCode: StatusCodes.Status404NotFound),
                };
            })
            .WithName("TransferOwnership").WithSummary("Make another login an owner and demote the caller to admin (owner only)");

        return app;
    }

    internal sealed record RedeemLinkRequest(Guid UserId, string? Code, BridgeSelection? Sharing = null);
}
