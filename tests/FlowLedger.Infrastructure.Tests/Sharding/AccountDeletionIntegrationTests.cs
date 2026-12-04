using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.SharedKernel.Encryption;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowLedger.Infrastructure.Tests.Sharding;

/// <summary>
/// #316 against two real Postgres servers with encryption on: request deletion (soft delete, locked), restore inside the grace period, then
/// purge after the grace period (keys destroyed, ciphertext unreadable, rows erased on the tenant's shard, directory login removed).
/// </summary>
public sealed class AccountDeletionIntegrationTests(KeyLifecycleFixture fx) : IClassFixture<KeyLifecycleFixture>
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoRevocation : ITenantProviderRevocation
    {
        public Task<IReadOnlyList<ProviderRevocationResult>> RevokeAllAsync(Guid tenantId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProviderRevocationResult>>([]);
    }

    private sealed class CountingBilling : ITenantBillingCancellation
    {
        public int Calls { get; private set; }

        public Task<int> CancelAllAsync(Guid tenantId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(1);
        }
    }

    private static async Task AddLoginAsync(DirectoryDb directory, Guid ledgerTenant)
    {
        await using var db = directory.Create();
        var tenantRef = (await db.Tenants.AsNoTracking().SingleAsync(t => t.LegacyTenantId == ledgerTenant)).TenantRef;
        db.Logins.Add(new DirectoryLoginRecord { Id = Guid.NewGuid(), Issuer = "test", Subject = "sub-" + ledgerTenant, TenantRef = tenantRef, CreatedUtc = FlowLedger.TestSupport.TestClock.Provider.GetUtcNow() });
        await db.SaveChangesAsync();
    }

    [DockerFact]
    public async Task Request_locks_restore_unlocks_and_the_purge_after_the_grace_period_shreds_and_erases()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        await KeyLifecycleFixture.AssignAsync(fx.Services, tenant, "two");
        await KeyLifecycleFixture.AssignAsync(fx.Services, other, "two");
        await KeyLifecycleFixture.SeedAsync(fx.Services, tenant, "doomed-1", "doomed-2");
        await KeyLifecycleFixture.SeedAsync(fx.Services, other, "bystander");
        var directory = fx.Services.GetRequiredService<DirectoryDb>();
        await AddLoginAsync(directory, tenant);

        var accountId = Guid.Parse((await ScalarAsync(fx.TwoConnection, $"SELECT id::text FROM accounts WHERE tenant_id = '{tenant}' ORDER BY id LIMIT 1"))!);
        var ciphertext = (await ScalarAsync(fx.TwoConnection, $"SELECT name FROM accounts WHERE id = '{accountId}'"))!;
        var context = new EncryptionContext(tenant, "accounts", "name", accountId.ToString("D"));
        var cipher = fx.Services.GetRequiredService<IEnvelopeCipher>();
        cipher.Decrypt(ciphertext, context).Should().StartWith("doomed");

        await using var scope = fx.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAccountDeletionStore>();
        var erasure = scope.ServiceProvider.GetRequiredService<ITenantErasure>();
        var billing = new CountingBilling();
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var request = new RequestAccountDeletionHandler(store, new NoRevocation(), billing, erasure, new AccountLifecycleOptions(true, 30), new FixedClock(now));

        // Wrong phrase changes nothing.
        (await request.HandleAsync(tenant, "nope")).ConfirmationMismatch.Should().BeTrue();
        (await store.IsLockedAsync(tenant)).Should().BeFalse();

        var scheduled = await request.HandleAsync(tenant, "DELETE MY DATA");
        scheduled.Done.Should().BeTrue();
        scheduled.Status!.PurgeAfterUtc.Should().Be(now.AddDays(30));
        billing.Calls.Should().Be(1, "the subscription is cancelled when deletion is requested");
        (await store.IsLockedAsync(tenant)).Should().BeTrue();
        (await store.ListLockedAsync()).Should().Contain(tenant).And.NotContain(other);
        (await store.GetAsync(tenant)).Pending.Should().BeTrue();

        // Nothing is erased yet, and a repeated request keeps the original dates without a second billing call.
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{tenant}'")).Should().Be(2);
        (await request.HandleAsync(tenant, "DELETE MY DATA")).Status!.PurgeAfterUtc.Should().Be(now.AddDays(30));
        billing.Calls.Should().Be(1);

        // Not due inside the grace period; restore works and unlocks.
        (await store.ListDueAsync(now.AddDays(29))).Should().NotContain(tenant);
        (await new CancelAccountDeletionHandler(store).HandleAsync(tenant)).Should().BeTrue();
        (await store.IsLockedAsync(tenant)).Should().BeFalse();
        (await store.ListLockedAsync()).Should().NotContain(tenant);
        (await new CancelAccountDeletionHandler(store).HandleAsync(tenant)).Should().BeFalse("nothing left to restore");
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{tenant}'")).Should().Be(2);

        // Delete again, let the grace period pass, purge.
        (await request.HandleAsync(tenant, "DELETE MY DATA")).Done.Should().BeTrue();
        var later = now.AddDays(31);
        (await store.ListDueAsync(later)).Should().Contain(tenant).And.NotContain(other);
        var purge = new PurgeDueAccountsHandler(store, scope.ServiceProvider.GetRequiredService<IAccountPurger>(), new FixedClock(later), NullLogger<PurgeDueAccountsHandler>.Instance);

        var pass = await purge.HandleAsync();

        pass.Failed.Should().BeEmpty();
        var purged = pass.Purged.Single(p => p.TenantId == tenant);
        purged.Shredded.Should().BeTrue();
        purged.KeyVersionsDestroyed.Should().Be(1);
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id = '{tenant}'")).Should().Be(0);
        (await ShardingFixture.CountAsync(fx.TwoConnection, $"SELECT count(*) FROM accounts WHERE tenant_id = '{tenant}'")).Should().Be(0);
        var open = () => cipher.Decrypt(ciphertext, context);
        open.Should().Throw<EnvelopeDecryptionException>("the key is destroyed, so surviving ciphertext can never be read");
        (await ShardingFixture.CountAsync(fx.DirectoryConnection, $"SELECT count(*) FROM directory.logins WHERE tenant_ref IN (SELECT tenant_ref FROM directory.tenants WHERE legacy_tenant_id = '{tenant}')")).Should().Be(0);
        (await ScalarAsync(fx.DirectoryConnection, $"SELECT status FROM directory.tenants WHERE legacy_tenant_id = '{tenant}'")).Should().Be("deleted");
        (await store.ListDueAsync(later)).Should().NotContain(tenant, "a purged tenant is never purged twice");
        (await ShardingFixture.CountAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action = 'tenant.account-purge' AND tenant_id IS NULL")).Should().BeGreaterThanOrEqualTo(1);

        // The bystander is untouched.
        (await KeyLifecycleFixture.ReadNamesAsync(fx.Services, other)).Should().Equal("bystander");
    }

    [DockerFact]
    public async Task The_household_tenant_and_unknown_tenants_cannot_be_scheduled()
    {
        await using var scope = fx.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAccountDeletionStore>();
        var erasure = scope.ServiceProvider.GetRequiredService<ITenantErasure>();
        var request = new RequestAccountDeletionHandler(store, new NoRevocation(), new CountingBilling(), erasure, new AccountLifecycleOptions(true, 30), TimeProvider.System);

        var household = FlowLedger.Infrastructure.TenancySettings.Legacy(fx.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()).LegacyTenantId;
        var refused = await request.HandleAsync(household, "DELETE MY DATA");
        refused.Done.Should().BeFalse();
        refused.Refusal.Should().NotBeNull();

        var unknown = await request.HandleAsync(Guid.NewGuid(), "DELETE MY DATA");
        unknown.Done.Should().BeFalse("a tenant outside the directory has nowhere to hold the pending state");
        (await store.IsLockedAsync(Guid.NewGuid())).Should().BeFalse();
    }

    private static async Task<string?> ScalarAsync(string connection, string sql)
    {
        await using var conn = new Npgsql.NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
