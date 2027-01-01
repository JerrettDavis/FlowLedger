using System.Security.Cryptography;
using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using FlowLedger.Infrastructure.Persistence.Repositories;
using FlowLedger.Infrastructure.Sharding;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Infrastructure.Tests.Sharding;
using FlowLedger.SharedKernel.Encryption;
using FlowLedger.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.TenantDirectory;

/// <summary>A stand-in for the real erasure service: only the household refusal matters to the re-key.</summary>
internal sealed class RefusingErasure(Guid household) : ITenantErasure
{
    public string? RefusalFor(Guid tenantId) => tenantId == household ? "The household tenant cannot be erased." : null;

    public Task<TenantErasureResult> EraseAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>
/// Issue #315: re-keying a tenant's ledger id to its HMAC derivation, and back, against two REAL Postgres servers (primary + directory on one, shard "two" on the
/// other) with column encryption and row-level security on. Reuses the shard-move fixture, so every table, policy and key path is the real one.
/// </summary>
public sealed class TenantRekeyTests(ShardMoveFixture fx) : IClassFixture<ShardMoveFixture>
{
    private static readonly byte[] RingKey = RandomNumberGenerator.GetBytes(32);
    private static readonly SecretKeyRing Ring = new(RingKey);

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "flowledger-rekey-" + Guid.NewGuid().ToString("N")[..8]);

    private DirectoryDb Directory => fx.Services.GetRequiredService<DirectoryDb>();

    private ILedgerTenantIdDeriver Deriver => fx.Services.GetRequiredService<ILedgerTenantIdDeriver>();

    private LedgerIdentityCache Identities => fx.Services.GetRequiredService<LedgerIdentityCache>();

    private TenantRekeyer Rekeyer(LedgerShards? shards = null, Guid? household = null) => new(
        shards ?? fx.Shards, fx.Resolver, Directory, Deriver, Identities, fx.Services.GetRequiredService<TenantKeyManager>(), fx.Services.GetRequiredService<IEnvelopeCipher>(),
        Ring, new RefusingErasure(household ?? Guid.NewGuid()), fx.Services.GetService<IAuditLog>(), TestClock.Provider, TimeSpan.Zero,
        new FlowLedger.Application.Features.Integrations.Plugins.PluginRegistry([new QuickBooks.QuickBooksPlugin(), new FlowLedger.Infrastructure.InvoiceNinja.InvoiceNinjaPlugin()]));

    private static RekeyOptions Options(string? artifacts = null, bool dry = false, bool snapshot = false, string? snapshotRoot = null) =>
        new(dry, Offline: false, artifacts ?? TempDir(), snapshotRoot, SkipSnapshot: !snapshot, FenceWait: TimeSpan.Zero);

    private Guid RefOf(Guid legacy)
    {
        using var db = Directory.Create();
        return db.Tenants.AsNoTracking().First(t => t.LegacyTenantId == legacy).TenantRef;
    }

    /// <summary>A directory-registered tenant with ledger data on <paramref name="shard"/>, a registry row, a login and a sealed Home Assistant webhook.</summary>
    private async Task<Guid> SeedAsync(string shard, string label)
    {
        var tenant = await fx.SeedTenantAsync(shard, label);
        var host = fx.Services.GetRequiredService<HostDb>();
        await using (var db = host.Create())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO tenants (id, status, created_utc) VALUES ({tenant}, 'active', now())");
            db.AppUsers.Add(AppUserRecord.Create(Guid.NewGuid(), "https://issuer.test", "sub-" + tenant.ToString("N"), null, label, tenant, false, FlowLedger.Application.Features.Users.TenantRole.Owner));
            await db.SaveChangesAsync();
        }

        var webhook = SecretBox.SealV2("https://ha.test/hook/" + label, Ring, SecretBox.Aad(tenant, EfHomeAssistantStore.Purpose));
        await using var conn = new NpgsqlConnection(Conn(shard));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT set_config('app.unscoped','on',false); INSERT INTO home_assistant_settings (tenant_id, enabled, webhook, share_amounts, include_names, lead_days, kinds, updated_utc) VALUES (@t, true, @w, false, false, 3, 'bills', now())", conn);
        cmd.Parameters.AddWithValue("t", tenant);
        cmd.Parameters.AddWithValue("w", webhook);
        await cmd.ExecuteNonQueryAsync();
        return tenant;
    }

    private string Conn(string shard) => shard == "two" ? fx.TwoConnection : fx.PrimaryConnection;

    private Task<long> LedgerRowsAsync(string shard, Guid tenant) => ShardMoveFixture.RowsOnAsync(Conn(shard), tenant);

    private async Task<string?> StateAsync(Guid tenantRef)
    {
        await using var db = Directory.Create();
        return (await db.Tenants.AsNoTracking().FirstAsync(t => t.TenantRef == tenantRef)).LedgerRekeyState;
    }

    [DockerFact]
    public async Task QuickBooks_links_and_credentials_follow_the_rekeyed_tenant()
    {
        var legacy = await SeedAsync("two", "books");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        const string purpose = QuickBooks.QuickBooksConnection.Purpose;
        var row = ProviderConnectionRecord.Create(legacy, $"QuickBooks-{Guid.NewGuid():N}", "quickbooks",
            "QuickBooks Online", "Connected", TestClock.Provider.GetUtcNow());
        await using (var scope = fx.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = legacy;
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            db.ProviderConnections.Add(row);
            db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
                SecretBox.SealV2("books-credential", Ring, SecretBox.Aad(legacy, purpose, row.Id));
            db.Add(new QuickBooksLink
            {
                TenantId = legacy,
                AccountId = Guid.NewGuid(),
                TransactionId = Guid.NewGuid(),
                RemoteAccount = "12",
                Company = "sandbox:123",
                Entity = "Deposit",
                RemoteId = "42"
            });
            await db.SaveChangesAsync();
        }

        var result = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);
        result.Outcome.Should().Be(RekeyOutcome.Done, result.Detail);
        result.SecretsResealed.Should().Be(2);
        await using var target = fx.Services.CreateAsyncScope();
        target.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = derived;
        var context = target.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        (await context.Set<QuickBooksLink>().SingleAsync()).RemoteId.Should().Be("42");
        var stored = await context.ProviderConnections.Where(x => x.Id == row.Id).Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        SecretBox.Open(stored, Ring, SecretBox.Aad(derived, purpose, row.Id)).Should().Be("books-credential");
        SecretBox.Open(stored, Ring, SecretBox.Aad(legacy, purpose, row.Id)).Should().BeNull();
    }
    [DockerFact]
    public async Task Rekey_round_trips_invoice_ninja_connection_secret()
    {
        var legacy = await SeedAsync("two", "ninja");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        const string purpose = "invoice-ninja";
        var row = ProviderConnectionRecord.Create(legacy, $"InvoiceNinja-{Guid.NewGuid():N}", "invoice-ninja",
            "Invoice Ninja", "Connected", TestClock.Provider.GetUtcNow());
        await using (var scope = fx.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = legacy;
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            db.ProviderConnections.Add(row);
            db.Entry(row).Property<string?>("BridgeSecrets").CurrentValue =
                SecretBox.SealV2("ninja-token", Ring, SecretBox.Aad(legacy, purpose, row.Id));
            await db.SaveChangesAsync();
        }

        var result = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);
        result.Outcome.Should().Be(RekeyOutcome.Done, result.Detail);
        await using var target = fx.Services.CreateAsyncScope();
        target.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = derived;
        var context = target.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
        var stored = await context.ProviderConnections.Where(x => x.Id == row.Id).Select(x => EF.Property<string>(x, "BridgeSecrets")).SingleAsync();
        SecretBox.Open(stored, Ring, SecretBox.Aad(derived, purpose, row.Id)).Should().Be("ninja-token");
    }

    [DockerFact]
    public async Task A_shared_invoice_ninja_connection_is_still_found_after_a_rekey()
    {
        var legacy = await SeedAsync("two", "ninja-shared");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        using var rig = new FlowLedger.Infrastructure.Tests.InvoiceNinja.InvoiceNinjaRig(encryptionKey: Convert.ToBase64String(RingKey));
        var setup = new FlowLedger.Application.Features.Integrations.Plugins.PluginSetup("https://invoicing.co", "inv-TOKEN-shared-1");

        // A request that names no login: in the API the tenant context's user IS the (ledger) tenant id, which the re-key changes.
        await using (var scope = fx.Services.CreateAsyncScope())
        {
            var tenant = scope.ServiceProvider.GetRequiredService<SwitchableTenant>();
            tenant.TenantId = legacy;
            await rig.Connection(scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>(), tenant).ConfigureAsync(setup, default);
        }

        var result = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);
        result.Outcome.Should().Be(RekeyOutcome.Done, result.Detail);

        async Task<T> AsDerived<T>(Func<FlowLedger.Infrastructure.InvoiceNinja.InvoiceNinjaConnection, Task<T>> act)
        {
            await using var scope = fx.Services.CreateAsyncScope();
            var tenant = scope.ServiceProvider.GetRequiredService<SwitchableTenant>();
            tenant.TenantId = derived;
            return await act(rig.Connection(scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>(), tenant));
        }

        (await AsDerived(c => c.StatusAsync(default))).State.Should().Be("Connected", "the shared connection's identity must not follow the ledger tenant id");
        (await AsDerived(c => c.TestAsync(default))).Ok.Should().BeTrue();
        await AsDerived(async c => { await c.DisconnectAsync(default); return 0; });
        (await AsDerived(c => c.StatusAsync(default))).State.Should().Be("NotConnected");
    }

    [DockerFact]
    public async Task A_dry_run_reports_what_would_change_and_changes_nothing()
    {
        var legacy = await SeedAsync("two", "dry");

        var report = await Rekeyer().RunAsync(RefOf(legacy), RekeyDirection.Forward, Options(dry: true), null, CancellationToken.None);

        report.Outcome.Should().Be(RekeyOutcome.DryRun, report.Detail);
        report.Rows["accounts"].Should().Be(3);
        report.EncryptedValues.Should().BeGreaterThan(0);
        report.HostRows.Should().BeGreaterThanOrEqualTo(2, "the registry row and the login");
        (await LedgerRowsAsync("two", legacy)).Should().Be(6);
        (await StateAsync(RefOf(legacy))).Should().BeNull();
        report.Artifact.Should().BeNull();
    }

    [DockerFact]
    public async Task A_re_key_moves_rows_envelopes_secrets_keys_and_host_rows_to_the_derived_id_and_the_old_id_stops_resolving()
    {
        var legacy = await SeedAsync("two", "rk");
        var bystander = await SeedAsync("two", "bystander");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        var ciphertextBefore = await ShardMoveFixture.RawNamesAsync(fx.TwoConnection, legacy);
        var indexer = fx.Services.GetRequiredService<IBlindIndexer>();
        var fingerprintBefore = BlindFingerprint.Of(indexer, legacy, "acct|2026-11-01|5.00|COFFEE");
        var keysBefore = fx.Services.GetRequiredService<TenantKeyManager>().VersionCount(legacy);

        var report = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);

        report.Outcome.Should().Be(RekeyOutcome.Done, report.Detail);
        report.EncryptedValues.Should().BeGreaterThan(0);
        report.SecretsResealed.Should().Be(1);
        report.KeyVersionsCopied.Should().Be(keysBefore);
        (await StateAsync(tenantRef)).Should().Be(LedgerIdentity.Rekeyed);
        (await LedgerRowsAsync("two", legacy)).Should().Be(0, "nothing is left under the old id");
        (await LedgerRowsAsync("two", derived)).Should().Be(6);

        // The envelopes were re-sealed (new bytes, new AAD) and open through the normal application path under the new id.
        var ciphertextAfter = await ShardMoveFixture.RawNamesAsync(fx.TwoConnection, derived);
        ciphertextAfter.Should().HaveCount(ciphertextBefore.Count).And.NotIntersectWith(ciphertextBefore);
        (await fx.PlainNamesAsync(derived)).Should().Equal("rk-account-0", "rk-account-1", "rk-account-2");

        // The sealed Home Assistant webhook opens only under its new binding.
        var stored = (string)(await ScalarAsync(fx.TwoConnection, $"SELECT webhook FROM home_assistant_settings WHERE tenant_id = '{derived}'"))!;
        SecretBox.Open(stored, Ring, SecretBox.Aad(derived, EfHomeAssistantStore.Purpose)).Should().Be("https://ha.test/hook/rk");
        SecretBox.Open(stored, Ring, SecretBox.Aad(legacy, EfHomeAssistantStore.Purpose)).Should().BeNull("the old binding no longer opens it");

        // Host rows followed the tenant, in the registry and the login directory.
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{derived}'")).Should().Be(1L);
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{legacy}'")).Should().Be(0L);
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM app_users WHERE tenant_id = '{derived}'")).Should().Be(1L);

        // Blind fingerprints keep matching: the salt followed the tenant, so the hash computed for the new id equals the one stored before.
        BlindFingerprint.Of(indexer, derived, "acct|2026-11-01|5.00|COFFEE").Should().Be(fingerprintBefore);

        // The old id is retired everywhere: blocked for requests, no longer resolving to the tenant.
        Identities.IsBlocked(legacy).Should().BeTrue();
        Identities.IsBlocked(derived).Should().BeFalse();
        fx.Resolver.Resolve(derived).Should().Be("two");
        var refs = new DirectoryTenantRefResolver(Directory, Deriver, TestClock.Provider);
        (await refs.ResolveAsync(legacy, CancellationToken.None)).Should().BeNull();
        (await refs.ResolveAsync(derived, CancellationToken.None)).Should().Be(tenantRef);

        // The tenant keeps working through the request path under the new id; the bystander is untouched.
        await using (var scope = fx.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<SwitchableTenant>().TenantId = derived;
            var db = scope.ServiceProvider.GetRequiredService<FlowLedgerDbContext>();
            (await db.Accounts.AsNoTracking().CountAsync()).Should().Be(3);
        }

        (await LedgerRowsAsync("two", bystander)).Should().Be(6);
        (await fx.PlainNamesAsync(bystander)).Should().Equal("bystander-account-0", "bystander-account-1", "bystander-account-2");

        // The rollback artifact and the audit trail never carry an old/new pair (the artifact carries neither id).
        var artifact = await File.ReadAllTextAsync(report.Artifact!);
        artifact.Should().Contain(tenantRef.ToString("D")).And.NotContain(legacy.ToString("D")).And.NotContain(derived.ToString("D"));
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM audit_events WHERE target LIKE '%{legacy}%' AND target LIKE '%{derived}%'")).Should().Be(0L);
        ((long)(await ScalarAsync(fx.PrimaryConnection, "SELECT count(*) FROM audit_events WHERE action LIKE 'tenant.rekey.%'"))!).Should().BeGreaterThanOrEqualTo(2);

        // Running it again is a no-op.
        (await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None)).Outcome.Should().Be(RekeyOutcome.AlreadyDone);
    }

    [DockerFact]
    public async Task A_rollback_restores_the_legacy_id_and_every_value_opens_again()
    {
        var legacy = await SeedAsync("two", "rb");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        var indexer = fx.Services.GetRequiredService<IBlindIndexer>();
        var fingerprint = BlindFingerprint.Of(indexer, legacy, "acct|2026-11-01|5.00|TEA");
        (await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None)).Outcome.Should().Be(RekeyOutcome.Done);

        var back = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Back, Options(), null, CancellationToken.None);

        back.Outcome.Should().Be(RekeyOutcome.Done, back.Detail);
        (await StateAsync(tenantRef)).Should().BeNull();
        (await LedgerRowsAsync("two", legacy)).Should().Be(6);
        (await LedgerRowsAsync("two", derived)).Should().Be(0);
        (await fx.PlainNamesAsync(legacy)).Should().Equal("rb-account-0", "rb-account-1", "rb-account-2");
        var stored = (string)(await ScalarAsync(fx.TwoConnection, $"SELECT webhook FROM home_assistant_settings WHERE tenant_id = '{legacy}'"))!;
        SecretBox.Open(stored, Ring, SecretBox.Aad(legacy, EfHomeAssistantStore.Purpose)).Should().Be("https://ha.test/hook/rb");
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{legacy}'")).Should().Be(1L);
        BlindFingerprint.Of(indexer, legacy, "acct|2026-11-01|5.00|TEA").Should().Be(fingerprint);
        Identities.IsBlocked(derived).Should().BeTrue();
        Identities.IsBlocked(legacy).Should().BeFalse();

        // And forward again works (the retained keys and the recorded salt do not get in the way).
        (await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None)).Outcome.Should().Be(RekeyOutcome.Done);
        (await fx.PlainNamesAsync(derived)).Should().Equal("rb-account-0", "rb-account-1", "rb-account-2");
    }

    [DockerFact]
    public async Task A_tenant_that_was_never_re_keyed_hashes_fingerprints_byte_for_byte_as_before()
    {
        var legacy = await SeedAsync("primary", "plain");
        var indexer = fx.Services.GetRequiredService<IBlindIndexer>();
        var salted = BlindFingerprint.Of(indexer, legacy, "acct|2026-11-01|5.00|PLAIN");

        // The same computation with no salt source at all (flag-off behaviour): identical.
        var unsalted = new BlindIndexer(fx.Services.GetRequiredService<TenantKeyManager>());
        BlindFingerprint.Of(unsalted, legacy, "acct|2026-11-01|5.00|PLAIN").Should().Be(salted);
        Identities.SaltFor(legacy).Should().Be(legacy);
    }

    [DockerFact]
    public async Task An_interrupted_re_key_stays_fenced_and_resumes_to_the_same_end_state()
    {
        var legacy = await SeedAsync("two", "rs");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);

        var crash = new RekeyHooks(Phase: phase => phase == "shard" ? throw new RekeyInterruptedException(phase) : Task.CompletedTask);
        var act = async () => await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), crash, CancellationToken.None);
        await act.Should().ThrowAsync<RekeyInterruptedException>();

        // The shard committed, the host rows did not: the tenant is fenced (both ids unsafe, the shard marker holds requests off) and half moved.
        (await StateAsync(tenantRef)).Should().Be(LedgerIdentity.Forward);
        Identities.Refresh();
        Identities.IsBlocked(legacy).Should().BeTrue();
        Identities.IsBlocked(derived).Should().BeTrue();
        Action fenced = () => fx.Resolver.Resolve(legacy);
        fenced.Should().Throw<TenantMovingException>();
        (await LedgerRowsAsync("two", derived)).Should().Be(6);
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{legacy}'")).Should().Be(1L);

        // A different operation is refused while it is in flight; the same one finishes it.
        var other = async () => await Rekeyer().RunAsync(tenantRef, RekeyDirection.Back, Options(), null, CancellationToken.None);
        await other.Should().ThrowAsync<RekeyRefusedException>().WithMessage("*in flight*");
        var resumed = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);

        resumed.Outcome.Should().Be(RekeyOutcome.Done, resumed.Detail);
        resumed.Resumed.Should().BeTrue();
        (await StateAsync(tenantRef)).Should().Be(LedgerIdentity.Rekeyed);
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM tenants WHERE id = '{derived}'")).Should().Be(1L);
        (await ScalarAsync(fx.PrimaryConnection, $"SELECT count(*) FROM app_users WHERE tenant_id = '{legacy}'")).Should().Be(0L);
        (await fx.PlainNamesAsync(derived)).Should().Equal("rs-account-0", "rs-account-1", "rs-account-2");
        fx.Resolver.Resolve(derived).Should().Be("two");
    }

    [DockerFact]
    public async Task A_verification_mismatch_rolls_the_shard_back_and_unfences_the_tenant()
    {
        var legacy = await SeedAsync("two", "vm");
        var tenantRef = RefOf(legacy);
        var derived = Deriver.Derive(tenantRef);
        var before = await ShardMoveFixture.RawNamesAsync(fx.TwoConnection, legacy);

        // Lose a row inside the transaction after the rewrite (as a write that got through the fence would): the content hash no longer matches.
        var tamper = new RekeyHooks(AfterWrite: async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand("DELETE FROM provider_connections WHERE tenant_id = @t", conn, tx);
            cmd.Parameters.AddWithValue("t", derived);
            await cmd.ExecuteNonQueryAsync();
        });

        var report = await Rekeyer().RunAsync(tenantRef, RekeyDirection.Forward, Options(), tamper, CancellationToken.None);

        report.Outcome.Should().Be(RekeyOutcome.AbortedVerifyMismatch, report.Detail);
        (await StateAsync(tenantRef)).Should().BeNull("the fence is lifted and the tenant is exactly as before");
        (await LedgerRowsAsync("two", legacy)).Should().Be(6);
        (await ShardMoveFixture.RawNamesAsync(fx.TwoConnection, legacy)).Should().Equal(before, "the envelopes were not re-sealed");
        fx.Resolver.Resolve(legacy).Should().Be("two");
        Identities.IsBlocked(legacy).Should().BeFalse();
    }

    [DockerFact]
    public async Task Refusals_leave_everything_untouched()
    {
        var legacy = await SeedAsync("two", "rf");
        var tenantRef = RefOf(legacy);

        // The household tenant keeps its configured id.
        var household = async () => await Rekeyer(household: legacy).RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);
        await household.Should().ThrowAsync<RekeyRefusedException>().WithMessage("*household*");

        // A rollback of a tenant that was never re-keyed.
        var back = async () => await Rekeyer().RunAsync(tenantRef, RekeyDirection.Back, Options(), null, CancellationToken.None);
        await back.Should().ThrowAsync<RekeyRefusedException>().WithMessage("*nothing to roll back*");

        // Sharding off has no directory fence, so the operator must assert the api and worker are stopped.
        var single = new LedgerShards(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:flowledger"] = fx.TwoConnection }).Build());
        var offline = async () => await Rekeyer(single).RunAsync(tenantRef, RekeyDirection.Forward, Options(), null, CancellationToken.None);
        await offline.Should().ThrowAsync<RekeyRefusedException>().WithMessage("*--offline*");

        // An unknown tenant.
        var unknown = async () => await Rekeyer().RunAsync(Guid.NewGuid(), RekeyDirection.Forward, Options(), null, CancellationToken.None);
        await unknown.Should().ThrowAsync<RekeyRefusedException>().WithMessage("*No tenant*");

        (await StateAsync(tenantRef)).Should().BeNull();
        (await LedgerRowsAsync("two", legacy)).Should().Be(6);
    }

    [DockerFact]
    public async Task A_real_run_takes_a_verified_snapshot_of_the_shard_host_and_directory_first()
    {
        var legacy = await SeedAsync("two", "snap");
        var root = TempDir();

        var report = await Rekeyer().RunAsync(RefOf(legacy), RekeyDirection.Forward, Options(snapshot: true, snapshotRoot: root), null, CancellationToken.None);

        report.Outcome.Should().Be(RekeyOutcome.Done, report.Detail);
        var snapshots = System.IO.Directory.GetDirectories(root);
        snapshots.Select(Path.GetFileName).Should().Contain(n => n!.StartsWith("prerekey-host-", StringComparison.Ordinal))
            .And.Contain(n => n!.StartsWith("prerekey-shard-two-", StringComparison.Ordinal))
            .And.Contain(n => n!.StartsWith("prerekey-directory-", StringComparison.Ordinal));
        foreach (var dir in snapshots)
        {
            (await DatabaseSnapshotService.VerifyAsync(dir)).Ok.Should().BeTrue();
        }
    }

    private static async Task<object?> ScalarAsync(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT set_config('app.unscoped','on',false); " + sql, conn);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.NextResultAsync();
        await r.ReadAsync();
        return r.GetValue(0);
    }
}
