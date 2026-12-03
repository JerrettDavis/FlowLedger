using System.Security.Cryptography;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Tests.Helpers;
using FlowLedger.Infrastructure.TenantDirectory;
using FlowLedger.SharedKernel.Encryption;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FlowLedger.Infrastructure.Tests.TenantDirectory;

/// <summary>ADR 0023 P2: ledger tenant id derivation and the startup guard. Pure unit tests (no database).</summary>
public sealed class LedgerTenantIdDerivationTests
{
    private static readonly string KeyB64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Derivation_is_deterministic_per_key_and_ref()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var tenantRef = Guid.NewGuid();
        new HmacLedgerTenantIdDeriver(key).Derive(tenantRef).Should().Be(new HmacLedgerTenantIdDeriver(key).Derive(tenantRef));
    }

    [Fact]
    public void Derivation_is_pinned_to_HMAC_SHA256_of_the_big_endian_ref_truncated_to_128_bits()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var tenantRef = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var mac = HMACSHA256.HashData(key, Convert.FromHexString("00112233445566778899aabbccddeeff"));
        new HmacLedgerTenantIdDeriver(key).Derive(tenantRef).Should().Be(new Guid(mac.AsSpan(0, 16), bigEndian: true));
    }

    [Fact]
    public void Different_refs_and_different_keys_give_different_ids()
    {
        var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
        var ids = Enumerable.Range(0, 500).Select(_ => deriver.Derive(Guid.NewGuid())).ToHashSet();
        ids.Should().HaveCount(500, "128-bit outputs of distinct inputs must not collide");

        var tenantRef = Guid.NewGuid();
        new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32)).Derive(tenantRef)
            .Should().NotBe(new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32)).Derive(tenantRef), "the id is only reproducible with the key");
    }

    [Fact]
    public void Derived_id_does_not_reveal_the_ref_and_flipping_a_ref_bit_changes_about_half_the_output_bits()
    {
        var deriver = new HmacLedgerTenantIdDeriver(RandomNumberGenerator.GetBytes(32));
        var total = 0;
        const int rounds = 400;
        for (var i = 0; i < rounds; i++)
        {
            var refBytes = RandomNumberGenerator.GetBytes(16);
            var flipped = (byte[])refBytes.Clone();
            flipped[i % 16] ^= (byte)(1 << (i % 8));
            var a = deriver.Derive(new Guid(refBytes, bigEndian: true)).ToByteArray(bigEndian: true);
            var b = deriver.Derive(new Guid(flipped, bigEndian: true)).ToByteArray(bigEndian: true);
            a.Should().NotEqual(refBytes);
            total += a.Zip(b, (x, y) => System.Numerics.BitOperations.PopCount((uint)(x ^ y))).Sum();
        }

        var meanFlipped = total / (double)rounds;
        meanFlipped.Should().BeInRange(54, 74, "an HMAC avalanches: about 64 of 128 bits change per input bit");
    }

    [Fact]
    public void A_short_key_is_rejected()
    {
        var act = () => new HmacLedgerTenantIdDeriver(new byte[16]);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Flag_off_registers_nothing_even_with_a_broken_configuration()
    {
        var services = new ServiceCollection();
        services.AddTenantDirectory(Config(("TenantProtection:Directory", "false"), ("ConnectionStrings:directory", "Host=a;Database=x"), ("ConnectionStrings:flowledger", "Host=a;Database=x")));
        services.Should().BeEmpty();
    }

    [Fact]
    public void Flag_absent_registers_nothing()
    {
        var services = new ServiceCollection();
        services.AddTenantDirectory(Config());
        services.Should().BeEmpty();
    }

    [Fact]
    public void Startup_fails_when_enabled_without_a_directory_connection()
    {
        var act = () => new ServiceCollection().AddTenantDirectory(Config(("TenantProtection:Directory", "true"), ("TenantProtection:DirectoryKey", KeyB64), ("ConnectionStrings:flowledger", "Host=a;Database=ledger")));
        act.Should().Throw<InvalidOperationException>().WithMessage("*ConnectionStrings:directory*");
    }

    [Theory]
    [InlineData("Host=db;Database=ledger;Username=u;Password=p", "Host=db;Database=ledger;Username=u;Password=p")]
    [InlineData("Host=db;Database=ledger;Username=u;Password=p", "Username=u;Database=ledger;Host=DB;Port=5432;Password=other")]
    public void Startup_fails_when_the_directory_is_the_same_store_as_the_ledger(string ledger, string directory)
    {
        var act = () => new ServiceCollection().AddTenantDirectory(Config(
            ("TenantProtection:Directory", "true"), ("TenantProtection:DirectoryKey", KeyB64), ("ConnectionStrings:flowledger", ledger), ("ConnectionStrings:directory", directory)));
        act.Should().Throw<InvalidOperationException>().WithMessage("*same store*");
    }

    [Fact]
    public void Startup_fails_when_enabled_without_a_key()
    {
        var act = () => new ServiceCollection().AddTenantDirectory(Config(
            ("TenantProtection:Directory", "true"), ("ConnectionStrings:flowledger", "Host=db;Database=ledger"), ("ConnectionStrings:directory", "Host=db;Database=directory")));
        act.Should().Throw<InvalidOperationException>().WithMessage("*directory key*");
    }

    [Fact]
    public void A_separate_database_or_user_passes_and_registers_the_directory_services()
    {
        var services = new ServiceCollection();
        services.AddTenantDirectory(Config(
            ("TenantProtection:Directory", "true"), ("TenantProtection:DirectoryKey", KeyB64),
            ("ConnectionStrings:flowledger", "Host=db;Database=ledger;Username=u"), ("ConnectionStrings:directory", "Host=db;Database=directory;Username=u")));

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITenantKeyStore>().Should().BeOfType<DirectoryTenantKeyStore>();
        provider.GetRequiredService<ILedgerTenantIdDeriver>().Should().BeOfType<HmacLedgerTenantIdDeriver>();
    }
}

/// <summary>ADR 0023 P2 against a real Postgres: durable key store with the real envelope manager, and the population command.</summary>
[Collection("Integration")]
public sealed class TenantDirectoryStoreTests(IntegrationTestFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class NullAuditor : IDekUnwrapAuditor
    {
        public void Unwrapped(DekUnwrapEvent unwrap)
        {
        }
    }

    private async Task<DirectoryDb> NewDirectoryAsync()
    {
        var name = "dir_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
        var db = new DirectoryDb(cs);
        await using var ctx = db.Create();
        await ctx.Database.MigrateAsync();
        return db;
    }

    private static (EnvelopeCipher Cipher, TenantKeyManager Keys) Engine(DirectoryDb directory, byte[] kek, byte[]? previous = null) =>
        Build(directory, new LocalKeyProvider(kek, previous is null ? null : [previous]));

    private static (EnvelopeCipher Cipher, TenantKeyManager Keys) Build(DirectoryDb directory, LocalKeyProvider provider)
    {
        var keys = new TenantKeyManager(provider, new DirectoryTenantKeyStore(directory), new NullAuditor(), TimeProvider.System, TimeSpan.FromMinutes(5));
        return (new EnvelopeCipher(keys), keys);
    }

    private static EncryptionContext Ctx(Guid tenant) => new(tenant, "transactions", "description", "row-1");

    [DockerFact]
    public async Task Keys_round_trip_through_the_directory_with_the_real_envelope_manager_across_a_restart()
    {
        var directory = await NewDirectoryAsync();
        var kek = RandomNumberGenerator.GetBytes(32);
        var tenant = Guid.NewGuid();

        var sealedText = Engine(directory, kek).Cipher.Encrypt("Coffee at Joe's", Ctx(tenant));

        // A new engine (empty DEK cache, as after a restart) must read the durable wrapped key.
        Engine(directory, kek).Cipher.Decrypt(sealedText, Ctx(tenant)).Should().Be("Coffee at Joe's");

        await using var db = directory.Create();
        var stored = await db.TenantKeys.AsNoTracking().SingleAsync(k => k.LedgerTenantId == tenant);
        stored.Version.Should().Be(1);
        stored.WrappedBlob.Should().HaveCount(12 + 16 + 32, "nonce | tag | wrapped 256-bit DEK; never the raw DEK");
    }

    [DockerFact]
    public async Task A_wrong_kek_cannot_open_the_stored_key()
    {
        var directory = await NewDirectoryAsync();
        var tenant = Guid.NewGuid();
        var sealedText = Engine(directory, RandomNumberGenerator.GetBytes(32)).Cipher.Encrypt("secret", Ctx(tenant));

        var act = () => Engine(directory, RandomNumberGenerator.GetBytes(32)).Cipher.Decrypt(sealedText, Ctx(tenant));

        act.Should().Throw<EnvelopeDecryptionException>();
    }

    [DockerFact]
    public async Task A_wrapped_key_row_copied_to_another_tenant_does_not_unwrap()
    {
        var directory = await NewDirectoryAsync();
        var kek = RandomNumberGenerator.GetBytes(32);
        var victim = Guid.NewGuid();
        var thief = Guid.NewGuid();
        var sealedText = Engine(directory, kek).Cipher.Encrypt("secret", Ctx(victim));
        var store = new DirectoryTenantKeyStore(directory);
        var row = store.GetKeys(victim).Single();
        store.Save(row with { TenantId = thief });

        var act = () => Engine(directory, kek).Cipher.Decrypt(sealedText, Ctx(thief));

        act.Should().Throw<EnvelopeDecryptionException>("the wrapped DEK is bound to (tenant, version)");
    }

    [DockerFact]
    public async Task Kek_rotation_rewraps_in_place_and_old_ciphertext_stays_readable()
    {
        var directory = await NewDirectoryAsync();
        var oldKek = RandomNumberGenerator.GetBytes(32);
        var newKek = RandomNumberGenerator.GetBytes(32);
        var tenant = Guid.NewGuid();
        var sealedText = Engine(directory, oldKek).Cipher.Encrypt("secret", Ctx(tenant));

        var rotated = Engine(directory, newKek, previous: oldKek);
        rotated.Keys.Rewrap(tenant).Should().Be(1);
        new DirectoryTenantKeyStore(directory).GetKeys(tenant).Single().Wrapped.KekId.Should().Be(new LocalKeyProvider(newKek).CurrentKekId);

        Engine(directory, newKek).Cipher.Decrypt(sealedText, Ctx(tenant)).Should().Be("secret", "the new KEK alone now suffices");
        Engine(directory, newKek).Keys.Rewrap(tenant).Should().Be(0, "rewrap is idempotent");
    }

    [DockerFact]
    public async Task Dek_rotation_adds_a_version_and_keeps_old_ciphertext_readable()
    {
        var directory = await NewDirectoryAsync();
        var kek = RandomNumberGenerator.GetBytes(32);
        var tenant = Guid.NewGuid();
        var engine = Engine(directory, kek);
        var v1 = engine.Cipher.Encrypt("one", Ctx(tenant));
        engine.Keys.RotateDek(tenant).Should().Be(2);
        var v2 = engine.Cipher.Encrypt("two", Ctx(tenant));

        var fresh = Engine(directory, kek).Cipher;
        v2.Should().StartWith("e1:2:");
        fresh.Decrypt(v1, Ctx(tenant)).Should().Be("one");
        fresh.Decrypt(v2, Ctx(tenant)).Should().Be("two");
    }

    [DockerFact]
    public async Task Racing_to_create_the_same_key_version_never_overwrites_the_winner()
    {
        var directory = await NewDirectoryAsync();
        var kek = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        var store = new DirectoryTenantKeyStore(directory);
        var tenant = Guid.NewGuid();
        var winner = new TenantKeyRecord(tenant, 1, kek.Wrap(RandomNumberGenerator.GetBytes(32), [1]), Now);
        var loser = new TenantKeyRecord(tenant, 1, kek.Wrap(RandomNumberGenerator.GetBytes(32), [1]), Now);
        store.Save(winner);

        var act = () => store.Save(loser);

        act.Should().Throw<InvalidOperationException>();
        store.GetKeys(tenant).Single().Wrapped.Blob.Should().Equal(winner.Wrapped.Blob);
    }

    // ---- population command ----

    private async Task<(Guid TenantA, Guid TenantB, Guid Orphan)> SeedLedgerAsync()
    {
        await fixture.ResetAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await Exec(conn, $"INSERT INTO tenants (id) VALUES ('{a}'), ('{b}')");
        await Exec(conn, $"""
            INSERT INTO app_users (id, issuer, subject, email, display_name, tenant_id, email_verified) VALUES
              (gen_random_uuid(), 'https://idp', 'sub-a', 'a@example.com', 'Alice', '{a}', true),
              (gen_random_uuid(), 'https://idp', 'sub-a2', 'a2@example.com', 'Alice Two', '{a}', false),
              (gen_random_uuid(), 'https://idp', 'sub-b', 'b@example.com', 'Bob', '{b}', true),
              (gen_random_uuid(), 'https://idp', 'sub-orphan', 'o@example.com', 'Olly', '{orphan}', true)
            """);
        return (a, b, orphan);
    }

    private static async Task Exec(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(long Tenants, long Users)> LedgerCountsAsync()
    {
        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT (SELECT count(*) FROM tenants), (SELECT count(*) FROM app_users)", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt64(0), r.GetInt64(1));
    }

    [DockerFact]
    public async Task Dry_run_reports_the_work_and_writes_nothing_not_even_the_schema()
    {
        var (_, _, _) = await SeedLedgerAsync();
        var name = "dir_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await Exec(admin, $"CREATE DATABASE {name}");
        }

        var directory = new DirectoryDb(new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name, Pooling = false }.ConnectionString);
        var before = await LedgerCountsAsync();

        var report = await new DirectoryPopulator(new HostDb(fixture.ConnectionString), directory, TimeProvider.System).RunAsync(dryRun: true, batchSize: 2);

        report.Should().Be(new DirectoryPopulationReport(true, 2, 2, 0, 4, 4, 0, 1));
        await using var db = directory.Create();
        (await db.Database.GetAppliedMigrationsAsync()).Should().BeEmpty("a dry run must not create the schema");
        (await LedgerCountsAsync()).Should().Be(before);
    }

    [DockerFact]
    public async Task Population_is_idempotent_resumable_and_never_alters_the_ledger()
    {
        var (a, b, orphan) = await SeedLedgerAsync();
        var directory = await NewDirectoryAsync();
        var ledgerBefore = await LedgerCountsAsync();
        var populator = new DirectoryPopulator(new HostDb(fixture.ConnectionString), directory, TimeProvider.System);

        // An interrupted earlier run left tenant A behind; batch size 1 then forces many commits.
        await using (var seed = directory.Create())
        {
            seed.Tenants.Add(new DirectoryTenantRecord { TenantRef = Guid.NewGuid(), LegacyTenantId = a, CreatedUtc = Now });
            await seed.SaveChangesAsync();
        }

        var first = await populator.RunAsync(dryRun: false, batchSize: 1);
        first.TenantsAlreadyPresent.Should().Be(1, "tenant A was already there from the 'interrupted' run");
        first.TenantsCreated.Should().Be(1);
        first.LoginsCreated.Should().Be(4);
        first.ImpliedTenantsCreated.Should().Be(1);

        var second = await populator.RunAsync(dryRun: false, batchSize: 3);
        second.TenantsCreated.Should().Be(0);
        second.LoginsCreated.Should().Be(0);
        second.LoginsAlreadyPresent.Should().Be(4);

        await using var read = directory.Create();
        (await read.Tenants.CountAsync()).Should().Be(3, "A, B and the orphan's implied tenant");
        (await read.Logins.CountAsync()).Should().Be(4);
        (await read.Shards.CountAsync(s => s.ShardName == "primary")).Should().Be(2, "shard rows exist for the tenants this run created");
        var refs = await read.Tenants.Select(t => t.TenantRef).ToListAsync();
        refs.Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty);
        refs.Should().NotContain([a, b, orphan], "tenant_ref is random, not the ledger id");
        var alice = await read.Logins.SingleAsync(l => l.Subject == "sub-a");
        alice.Email.Should().Be("a@example.com");
        (await read.Tenants.SingleAsync(t => t.TenantRef == alice.TenantRef)).LegacyTenantId.Should().Be(a);
        (await LedgerCountsAsync()).Should().Be(ledgerBefore);
    }

    [Fact]
    public void The_ledger_model_and_the_directory_model_share_no_entities()
    {
        using var ledger = new HostDb("Host=localhost;Database=x").Create();
        using var directory = new DirectoryDbContext(DirectoryDb.Options("Host=localhost;Database=y"));

        var ledgerTypes = ledger.Model.GetEntityTypes().Select(t => t.ClrType.FullName).ToList();
        var directoryTypes = directory.Model.GetEntityTypes().Select(t => t.ClrType.FullName).ToList();

        ledgerTypes.Should().NotContain(t => t!.StartsWith("FlowLedger.Infrastructure.TenantDirectory", StringComparison.Ordinal));
        directoryTypes.Should().OnlyContain(t => t!.StartsWith("FlowLedger.Infrastructure.TenantDirectory", StringComparison.Ordinal));
        directory.Model.GetEntityTypes().Select(t => t.GetSchema()).Should().OnlyContain(s => s == "directory");
    }
}
