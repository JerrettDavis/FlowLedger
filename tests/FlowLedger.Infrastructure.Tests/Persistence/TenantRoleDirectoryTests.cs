using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FlowLedger.Infrastructure.Tests.Persistence;

/// <summary>Per-login tenant roles in the directory (#353) against a real Postgres: backfill, link-code roles and the last-Owner rules.</summary>
public sealed class TenantRoleDirectoryTests : IAsyncLifetime
{
    private static readonly Guid Legacy = new("00000000-0000-0000-0000-000000000001");
    private const string Iss = "https://auth.example/application/o/flowledger/";

    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        await MigrateAsync(_pg.GetConnectionString(), null);
    }

    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        var options = new DbContextOptionsBuilder<FlowLedgerDbContext>()
            .UseNpgsql(connectionString, n => n.MigrationsAssembly(typeof(FlowLedgerDbContext).Assembly.GetName().Name))
            .Options;
        await using var ctx = new FlowLedgerDbContext(options, new NoOpDomainEventDispatcher(), UnscopedTenantContext.Instance);
        await ctx.GetService<IMigrator>().MigrateAsync(target);
    }

    private EfUserDirectory Dir(bool roles, LegacyTenantClaim? claim = null) =>
        new(new HostDb(_pg.GetConnectionString()), claim ?? new LegacyTenantClaim(Legacy, null), new TenantRolesOptions(roles));

    private static ExternalIdentity Id(string sub, string? email = null, bool verified = true) => new(Iss, sub, email, sub, verified);

    [Fact]
    public async Task Migration_BackfillsExistingLoginsAsOwner_AndLeavesNoColumnDefault()
    {
        var db = new NpgsqlConnectionStringBuilder(_pg.GetConnectionString()) { Database = "pre_roles", Pooling = false }.ConnectionString;
        await using (var admin = new NpgsqlConnection(_pg.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand("CREATE DATABASE pre_roles", admin);
            await create.ExecuteNonQueryAsync();
        }

        await MigrateAsync(db, "20261203204314_WidenOwnedTextColumns");
        await using (var conn = new NpgsqlConnection(db))
        {
            await conn.OpenAsync();
            await using var insert = new NpgsqlCommand(
                $"INSERT INTO app_users (id, issuer, subject, tenant_id) VALUES (gen_random_uuid(), '{Iss}', 'old-1', '{Legacy}'), (gen_random_uuid(), '{Iss}', 'old-2', '{Legacy}')", conn);
            await insert.ExecuteNonQueryAsync();
        }

        await MigrateAsync(db, null);
        await using var check = new NpgsqlConnection(db);
        await check.OpenAsync();
        await using var roles = new NpgsqlCommand("SELECT tenant_role FROM app_users", check);
        await using var reader = await roles.ExecuteReaderAsync();
        var seen = 0;
        while (await reader.ReadAsync())
        {
            reader.GetString(0).Should().Be("owner");
            seen++;
        }

        seen.Should().Be(2);
        await reader.CloseAsync();

        await using var defaults = new NpgsqlCommand(
            "SELECT column_default FROM information_schema.columns WHERE table_name = 'app_users' AND column_name = 'tenant_role'", check);
        (await defaults.ExecuteScalarAsync()).Should().Be(DBNull.Value, "a forgotten role must fail, not become Owner");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewTenantCreatorAndConfiguredHouseholdOwners_AreOwners(bool enabled)
    {
        var dir = Dir(enabled, new LegacyTenantClaim(Legacy, null, "household-1"));
        var fresh = await dir.ResolveAsync(Id("fresh"));
        var household = await dir.ResolveAsync(Id("household-1"));
        (await dir.GetRoleAsync(fresh.TenantId, fresh.UserId)).Should().Be(TenantRole.Owner);
        (await dir.GetRoleAsync(Legacy, household.UserId)).Should().Be(TenantRole.Owner);
    }

    [Fact]
    public async Task AutoLinkedLogin_IsMember_WhenRolesAreOn_AndOwner_WhenOff()
    {
        var claim = new LegacyTenantClaim(Legacy, null, AutoLinkVerifiedEmail: true);
        foreach (var enabled in new[] { true, false })
        {
            var dir = Dir(enabled, claim);
            var mail = $"me{enabled}@home.com";
            var first = await dir.ResolveAsync(Id($"one-{enabled}", mail));
            var second = await dir.ResolveAsync(Id($"two-{enabled}", mail));
            second.TenantId.Should().Be(first.TenantId);
            (await dir.GetRoleAsync(first.TenantId, second.UserId)).Should().Be(enabled ? TenantRole.Member : TenantRole.Owner);
        }
    }

    [Fact]
    public async Task LinkCode_CarriesItsRole_AndDefaultsToMember()
    {
        var dir = Dir(true);
        var main = await dir.ResolveAsync(Id("main"));
        var viewer = await dir.ResolveAsync(Id("viewer"));
        var plain = await dir.ResolveAsync(Id("plain"));

        var viewerCode = await dir.CreateLinkCodeAsync(main.TenantId, TenantRole.Viewer);
        (await dir.RedeemLinkCodeAsync(viewer.UserId, viewerCode.Code)).Should().Be(LinkOutcome.Linked);
        (await dir.GetRoleAsync(main.TenantId, viewer.UserId)).Should().Be(TenantRole.Viewer);

        var defaultCode = await ((IUserDirectory)dir).CreateLinkCodeAsync(main.TenantId);
        (await dir.RedeemLinkCodeAsync(plain.UserId, defaultCode.Code)).Should().Be(LinkOutcome.Linked);
        (await dir.GetRoleAsync(main.TenantId, plain.UserId)).Should().Be(TenantRole.Member);
    }

    [Fact]
    public async Task RolesOff_RedeemedLoginBecomesOwner_SoCurrentBehaviourIsUnchanged()
    {
        var dir = Dir(false);
        var main = await dir.ResolveAsync(Id("main"));
        var alt = await dir.ResolveAsync(Id("alt"));
        var code = await dir.CreateLinkCodeAsync(main.TenantId, TenantRole.Viewer);
        await dir.RedeemLinkCodeAsync(alt.UserId, code.Code);
        (await dir.GetRoleAsync(main.TenantId, alt.UserId)).Should().Be(TenantRole.Owner);
        (await dir.UnlinkAsync(main.TenantId, main.UserId)).Should().BeTrue("with roles off any login can be unlinked while another remains");
    }

    [Fact]
    public async Task LastOwner_CannotBeDemoted_Unlinked_OrWalkAwayByRedeeming()
    {
        var dir = Dir(true);
        var main = await dir.ResolveAsync(Id("main"));
        var other = await dir.ResolveAsync(Id("other"));
        var member = await dir.ResolveAsync(Id("member"));
        await dir.RedeemLinkCodeAsync(member.UserId, (await dir.CreateLinkCodeAsync(main.TenantId, TenantRole.Member)).Code);

        (await dir.SetRoleAsync(main.TenantId, main.UserId, TenantRole.Admin)).Should().Be(SetRoleOutcome.LastOwner);
        (await dir.UnlinkAsync(main.TenantId, main.UserId)).Should().BeFalse();

        var elsewhere = (await dir.CreateLinkCodeAsync(other.TenantId, TenantRole.Member)).Code;
        (await dir.RedeemLinkCodeAsync(main.UserId, elsewhere)).Should().Be(LinkOutcome.LastOwner);
        (await dir.GetRoleAsync(main.TenantId, main.UserId)).Should().Be(TenantRole.Owner);
        (await dir.RedeemLinkCodeAsync(other.UserId, elsewhere)).Should().Be(LinkOutcome.AlreadyLinked, "the refused redemption did not consume the code");

        // A second Owner lifts the restriction.
        (await dir.SetRoleAsync(main.TenantId, member.UserId, TenantRole.Owner)).Should().Be(SetRoleOutcome.Changed);
        (await dir.SetRoleAsync(main.TenantId, main.UserId, TenantRole.Admin)).Should().Be(SetRoleOutcome.Changed);
        (await dir.SetRoleAsync(main.TenantId, member.UserId, TenantRole.Viewer)).Should().Be(SetRoleOutcome.LastOwner);
    }

    [Fact]
    public async Task SetRole_ReportsUnchangedAndUnknownLogins()
    {
        var dir = Dir(true);
        var main = await dir.ResolveAsync(Id("main"));
        (await dir.SetRoleAsync(main.TenantId, main.UserId, TenantRole.Owner)).Should().Be(SetRoleOutcome.Unchanged);
        (await dir.SetRoleAsync(main.TenantId, Guid.NewGuid(), TenantRole.Admin)).Should().Be(SetRoleOutcome.NotFound);
        (await dir.SetRoleAsync(Guid.NewGuid(), main.UserId, TenantRole.Admin)).Should().Be(SetRoleOutcome.NotFound, "a login is only reachable through its own tenant");
    }

    [Fact]
    public async Task TransferOwnership_PromotesTargetAndDemotesCallerToAdmin_Atomically()
    {
        var dir = Dir(true);
        var main = await dir.ResolveAsync(Id("main"));
        var spouse = await dir.ResolveAsync(Id("spouse"));
        await dir.RedeemLinkCodeAsync(spouse.UserId, (await dir.CreateLinkCodeAsync(main.TenantId, TenantRole.Admin)).Code);

        (await dir.TransferOwnershipAsync(main.TenantId, spouse.UserId, main.UserId)).Should().Be(TransferOutcome.NotOwner);
        (await dir.TransferOwnershipAsync(main.TenantId, main.UserId, main.UserId)).Should().Be(TransferOutcome.SameLogin);
        (await dir.TransferOwnershipAsync(main.TenantId, main.UserId, Guid.NewGuid())).Should().Be(TransferOutcome.NotFound);
        (await dir.TransferOwnershipAsync(main.TenantId, main.UserId, spouse.UserId)).Should().Be(TransferOutcome.Transferred);

        (await dir.GetRoleAsync(main.TenantId, spouse.UserId)).Should().Be(TenantRole.Owner);
        (await dir.GetRoleAsync(main.TenantId, main.UserId)).Should().Be(TenantRole.Admin);
        (await dir.ListLoginsAsync(main.TenantId)).Count(l => l.Role == TenantRole.Owner).Should().Be(1);
    }

    [Fact]
    public async Task DetachedLogin_BecomesOwnerOfItsFreshTenant()
    {
        var dir = Dir(true);
        var main = await dir.ResolveAsync(Id("main"));
        var alt = await dir.ResolveAsync(Id("alt"));
        await dir.RedeemLinkCodeAsync(alt.UserId, (await dir.CreateLinkCodeAsync(main.TenantId, TenantRole.Viewer)).Code);
        (await dir.UnlinkAsync(main.TenantId, alt.UserId)).Should().BeTrue();
        var again = await dir.ResolveAsync(Id("alt"));
        (await dir.GetRoleAsync(again.TenantId, again.UserId)).Should().Be(TenantRole.Owner);
    }
}
