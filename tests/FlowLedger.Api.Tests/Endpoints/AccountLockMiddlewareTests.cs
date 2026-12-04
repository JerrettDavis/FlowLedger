using System.Net;
using FlowLedger.Api.Middleware;
using FlowLedger.Api.Tenancy;
using FlowLedger.Application.Features.Users;
using FlowLedger.SharedKernel;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Api.Tests.Endpoints;

/// <summary>#316: a tenant pending deletion is read-only: every /api route is refused with 423 except /api/account (status, restore, export).</summary>
public sealed class AccountLockMiddlewareTests
{
    private sealed class Tenant : ITenantContext
    {
        public Guid TenantId { get; } = Guid.NewGuid();

        public Guid UserId => TenantId;
    }

    private sealed class ThrowingTenant : ITenantContext
    {
        public Guid TenantId => throw new TenantResolutionException();

        public Guid UserId => throw new TenantResolutionException();
    }

    private sealed class Locks(HashSet<Guid> locked) : IAccountDeletionStore
    {
        public Task<bool> IsLockedAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(locked.Contains(tenantId));

        public Task<AccountDeletionStatus> GetAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<AccountDeletionStatus?> RequestAsync(Guid tenantId, DateTimeOffset requestedUtc, DateTimeOffset purgeAfterUtc, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> CancelAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlySet<Guid>> ListLockedAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> ListDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkPurgedAsync(Guid tenantId, DateTimeOffset purgedUtc, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static async Task<HttpClient> ClientAsync(ITenantContext tenant, bool locked)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(tenant);
        builder.Services.AddSingleton<IAccountDeletionStore>(new Locks(locked ? [tenant is Tenant t ? t.TenantId : Guid.Empty] : []));
        var app = builder.Build();
        app.UseMiddleware<AccountLockMiddleware>();
        app.MapGet("/api/accounts", () => "ok");
        app.MapGet("/api/account/export", () => "export");
        app.MapGet("/api/account/deletion", () => "status");
        app.MapGet("/health", () => "up");
        await app.StartAsync();
        return app.GetTestClient();
    }

    [Fact]
    public async Task A_locked_tenant_gets_423_everywhere_except_the_account_routes_and_non_api_paths()
    {
        var client = await ClientAsync(new Tenant(), locked: true);

        (await client.GetAsync("/api/accounts")).StatusCode.Should().Be(HttpStatusCode.Locked);
        (await client.GetAsync("/api/account/export")).StatusCode.Should().Be(HttpStatusCode.OK, "the final export must stay reachable");
        (await client.GetAsync("/api/account/deletion")).StatusCode.Should().Be(HttpStatusCode.OK, "so must the status and restore routes");
        (await client.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unlocked_tenant_is_not_affected()
    {
        var client = await ClientAsync(new Tenant(), locked: false);

        (await client.GetAsync("/api/accounts")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_request_without_a_resolvable_tenant_is_left_for_the_normal_handling()
    {
        var client = await ClientAsync(new ThrowingTenant(), locked: true);

        (await client.GetAsync("/api/accounts")).StatusCode.Should().Be(HttpStatusCode.OK, "the lock only acts on a verified tenant; authentication and tenant resolution refuse the rest");
    }
}
