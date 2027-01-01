using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>The many-to-many external_links table: one remote record may link several local rows and vice versa.</summary>
[Collection("Integration")]
public sealed class ExternalLinkTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static ExternalLink Link(Guid tenant, Guid localId, string remoteId = "pay-1", string localKind = "invoice") => new()
    {
        TenantId = tenant,
        PluginId = "invoice-ninja",
        Scope = "company-1",
        RemoteKind = "payment",
        RemoteId = remoteId,
        LocalKind = localKind,
        LocalId = localId,
        LinkedAt = TestClock.Instant,
    };

    [DockerFact]
    public async Task Same_remote_can_link_to_two_local_rows()
    {
        var tenant = TestTenantContext.New();
        await using (var ctx = fixture.CreateDbContext(tenant))
        {
            ctx.Add(Link(tenant.TenantId, Guid.NewGuid()));
            ctx.Add(Link(tenant.TenantId, Guid.NewGuid()));
            await ctx.SaveChangesAsync();
        }

        await using var read = fixture.CreateDbContext(tenant);
        (await read.Set<ExternalLink>().CountAsync(x => x.RemoteId == "pay-1")).Should().Be(2);
    }

    [DockerFact]
    public async Task Duplicate_exact_link_is_rejected()
    {
        var tenant = TestTenantContext.New();
        var local = Guid.NewGuid();
        await using (var ctx = fixture.CreateDbContext(tenant))
        {
            ctx.Add(Link(tenant.TenantId, local));
            await ctx.SaveChangesAsync();
        }

        await using var dup = fixture.CreateDbContext(tenant);
        dup.Add(Link(tenant.TenantId, local));
        var act = () => dup.SaveChangesAsync();
        (await act.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [DockerFact]
    public async Task Other_tenant_cannot_read_or_write_links()
    {
        var a = TestTenantContext.New();
        var b = TestTenantContext.New();
        var local = Guid.NewGuid();
        await using (var ctx = fixture.CreateDbContext(a))
        {
            ctx.Add(Link(a.TenantId, local));
            await ctx.SaveChangesAsync();
        }

        await using (var read = fixture.CreateDbContext(b))
        {
            (await read.Set<ExternalLink>().CountAsync()).Should().Be(0);
        }

        // The same exact tuple under another tenant is a different row, not a duplicate of A's.
        await using (var ctx = fixture.CreateDbContext(b))
        {
            ctx.Add(Link(b.TenantId, local));
            await ctx.SaveChangesAsync();
        }

        await using var again = fixture.CreateDbContext(a);
        (await again.Set<ExternalLink>().CountAsync()).Should().Be(1);
    }
}
