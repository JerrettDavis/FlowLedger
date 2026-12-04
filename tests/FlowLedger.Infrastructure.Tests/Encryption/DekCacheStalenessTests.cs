using System.Security.Cryptography;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.SharedKernel.Encryption;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>
/// Issue #314: pins how long a running process keeps using a DEK after a rotation or crypto-shred. In the process that performs the
/// operation the cache is dropped at once; any other process keeps its copy for at most <c>DekCacheTtl</c> (the documented bound).
/// </summary>
public sealed class DekCacheStalenessTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class NoAudit : IDekUnwrapAuditor
    {
        public void Unwrapped(DekUnwrapEvent unwrap)
        {
        }
    }

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private static TenantKeyManager Process(byte[] kek, InMemoryTenantKeyStore store, FakeTimeProvider clock) =>
        new(new LocalKeyProvider(kek), store, new NoAudit(), clock, Ttl);

    private static EncryptionContext Ctx(Guid tenant) => new(tenant, "transactions", "description", "row-1");

    [Fact]
    public void The_rotating_process_writes_under_the_new_version_immediately()
    {
        var clock = new FakeTimeProvider();
        var keys = Process(RandomNumberGenerator.GetBytes(32), new InMemoryTenantKeyStore(), clock);
        var cipher = new EnvelopeCipher(keys);
        var tenant = Guid.NewGuid();
        cipher.Encrypt("a", Ctx(tenant)).Should().StartWith("e1:1:");

        keys.RotateDek(tenant);

        cipher.Encrypt("b", Ctx(tenant)).Should().StartWith("e1:2:", "no TTL wait in the process that rotated");
    }

    [Fact]
    public void Another_process_keeps_the_old_version_until_the_ttl_lapses_then_picks_up_the_rotation()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var store = new InMemoryTenantKeyStore();
        var clock = new FakeTimeProvider();
        var running = new EnvelopeCipher(Process(kek, store, clock));
        var operatorKeys = Process(kek, store, clock);
        var tenant = Guid.NewGuid();
        running.Encrypt("a", Ctx(tenant)).Should().StartWith("e1:1:");

        operatorKeys.RotateDek(tenant);

        running.Encrypt("b", Ctx(tenant)).Should().StartWith("e1:1:", "documented staleness: still inside DekCacheTtl");
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        running.Encrypt("c", Ctx(tenant)).Should().StartWith("e1:2:", "bounded by the TTL");
    }

    [Fact]
    public void Crypto_shred_cuts_the_shredding_process_off_at_once()
    {
        var store = new InMemoryTenantKeyStore();
        var keys = Process(RandomNumberGenerator.GetBytes(32), store, new FakeTimeProvider());
        var cipher = new EnvelopeCipher(keys);
        var tenant = Guid.NewGuid();
        var sealedText = cipher.Encrypt("secret", Ctx(tenant));
        cipher.Decrypt(sealedText, Ctx(tenant)).Should().Be("secret");

        store.DeleteKeys(tenant);
        keys.Forget(tenant);

        var act = () => cipher.Decrypt(sealedText, Ctx(tenant));
        act.Should().Throw<Exception>("a shredded tenant must not decrypt, even inside the TTL");
        store.GetKeys(tenant).Should().BeEmpty("decrypting never mints a key");
    }

    [Fact]
    public void Another_process_can_still_decrypt_a_shredded_tenant_until_the_ttl_lapses()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var store = new InMemoryTenantKeyStore();
        var clock = new FakeTimeProvider();
        var running = new EnvelopeCipher(Process(kek, store, clock));
        var tenant = Guid.NewGuid();
        var sealedText = running.Encrypt("secret", Ctx(tenant));

        store.DeleteKeys(tenant);

        running.Decrypt(sealedText, Ctx(tenant)).Should().Be("secret", "documented staleness: the DEK is still cached");
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var act = () => running.Decrypt(sealedText, Ctx(tenant));
        act.Should().Throw<Exception>("the cache lapsed and the key is gone");
    }
}
