using System.Security.Cryptography;
using FlowLedger.Api.Middleware;
using FlowLedger.Api.Tenancy;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace FlowLedger.Api.Tests.Security;

/// <summary>
/// Issue #315: after a tenant's ledger id is re-keyed, a stale session or signed header still naming the old id must be refused like a missing tenant header
/// (HTTP 401), never read an empty tenant or write orphan rows under it. With the directory off (no cache registered) the middleware does nothing.
/// </summary>
public sealed class RetiredTenantMiddlewareTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("flowledger_directory").Build();
    private readonly Guid _legacy = Guid.NewGuid();
    private readonly Guid _plain = Guid.NewGuid();
    private Guid _derived;
    private LedgerIdentityCache _cache = null!;

    public async Task InitializeAsync()
    {
        await _db.StartAsync();
        var directory = new DirectoryDb(_db.GetConnectionString());
        await using (var ctx = directory.Create())
        {
            await ctx.Database.MigrateAsync();
            var tenantRef = new Guid(RandomNumberGenerator.GetBytes(16));
            ctx.Tenants.Add(new DirectoryTenantRecord { TenantRef = tenantRef, LegacyTenantId = _legacy, LedgerRekeyState = LedgerIdentity.Rekeyed, LedgerIndexSalt = _legacy, CreatedUtc = TestClock.Instant });
            ctx.Tenants.Add(new DirectoryTenantRecord { TenantRef = new Guid(RandomNumberGenerator.GetBytes(16)), LegacyTenantId = _plain, CreatedUtc = TestClock.Instant });
            await ctx.SaveChangesAsync();
            var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
            _derived = deriver.Derive(tenantRef);
            _cache = new LedgerIdentityCache(directory, deriver, TestClock.Provider);
        }
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private static async Task<bool> PassesAsync(IServiceProvider services, Guid? tenant)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        if (tenant is { } id)
        {
            context.Request.Headers["X-Tenant-Id"] = id.ToString();
        }

        var reached = false;
        await new RetiredTenantMiddleware(_ => { reached = true; return Task.CompletedTask; }).InvokeAsync(context);
        return reached;
    }

    [Fact]
    public async Task A_request_carrying_the_retired_id_is_refused_and_the_current_ids_pass()
    {
        var services = new ServiceCollection().AddSingleton(_cache).BuildServiceProvider();

        var stale = async () => await PassesAsync(services, _legacy);
        await stale.Should().ThrowAsync<TenantResolutionException>();
        (await PassesAsync(services, _derived)).Should().BeTrue("the tenant's current id is not blocked here (the derived key differs in this test, so it is simply unknown)");
        (await PassesAsync(services, _plain)).Should().BeTrue("a tenant that was never re-keyed is untouched");
        (await PassesAsync(services, Guid.NewGuid())).Should().BeTrue("unknown ids are the tenant context's business, not this guard's");
        (await PassesAsync(services, null)).Should().BeTrue("a missing header is handled by the tenant context");
    }

    [Fact]
    public async Task With_the_directory_off_nothing_is_checked()
    {
        var services = new ServiceCollection().BuildServiceProvider();

        (await PassesAsync(services, _legacy)).Should().BeTrue();
    }
}
