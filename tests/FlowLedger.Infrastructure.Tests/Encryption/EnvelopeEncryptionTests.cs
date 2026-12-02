using System.Security.Cryptography;
using CsCheck;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.SharedKernel.Encryption;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>ADR 0023 P1: envelope cipher, key wrapping, rotation, blind index, cache and audit. Pure unit tests (no database).</summary>
public sealed class EnvelopeEncryptionTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingAuditor : IDekUnwrapAuditor
    {
        public List<DekUnwrapEvent> Events { get; } = [];

        public void Unwrapped(DekUnwrapEvent unwrap) => Events.Add(unwrap);
    }

    private sealed record Rig(
        EnvelopeCipher Cipher, BlindIndexer Blind, TenantKeyManager Keys, InMemoryTenantKeyStore Store, RecordingAuditor Audit, FakeTimeProvider Clock, byte[] Kek);

    private static Rig NewRig(byte[]? kek = null, InMemoryTenantKeyStore? store = null, TimeSpan? ttl = null)
    {
        kek ??= RandomNumberGenerator.GetBytes(32);
        store ??= new InMemoryTenantKeyStore();
        var audit = new RecordingAuditor();
        var clock = new FakeTimeProvider();
        var keys = new TenantKeyManager(new LocalKeyProvider(kek), store, audit, clock, ttl ?? TimeSpan.FromMinutes(5));
        return new Rig(new EnvelopeCipher(keys), new BlindIndexer(keys), keys, store, audit, clock, kek);
    }

    private static EncryptionContext Ctx(Guid? tenant = null, string table = "transactions", string column = "description", string? row = null) =>
        new(tenant ?? Guid.Parse("11111111-1111-1111-1111-111111111111"), table, column, row ?? "row-1");

    [Fact]
    public void Round_trips_text_and_bytes_and_uses_the_envelope_shape()
    {
        var rig = NewRig();
        var sealedText = rig.Cipher.Encrypt("Coffee at Joe's", Ctx());
        sealedText.Should().StartWith("e1:1:");
        rig.Cipher.IsEnvelope(sealedText).Should().BeTrue();
        rig.Cipher.Decrypt(sealedText, Ctx()).Should().Be("Coffee at Joe's");

        var raw = RandomNumberGenerator.GetBytes(100);
        rig.Cipher.DecryptBytes(rig.Cipher.EncryptBytes(raw, Ctx()), Ctx()).Should().Equal(raw);
        rig.Cipher.Encrypt("same", Ctx()).Should().NotBe(rig.Cipher.Encrypt("same", Ctx()), "the nonce is random");
    }

    [Fact]
    public void Round_trips_for_arbitrary_text_and_contexts()
    {
        var rig = NewRig();
        Gen.Select(Gen.String, Gen.Guid, Gen.String, Gen.String, Gen.String)
            .Sample((text, tenant, table, column, row) =>
            {
                var ctx = new EncryptionContext(tenant, table, column, row);
                rig.Cipher.Decrypt(rig.Cipher.Encrypt(text, ctx), ctx).Should().Be(text);
            }, iter: 200);
    }

    [Fact]
    public void Any_change_of_tenant_table_column_or_row_fails_to_decrypt()
    {
        var rig = NewRig();
        var a = new EncryptionContext(Guid.NewGuid(), "t", "c", "r");
        var b = new EncryptionContext(Guid.NewGuid(), "t", "c", "r");
        rig.Cipher.Encrypt("x", b); // second tenant has its own key
        var env = rig.Cipher.Encrypt("secret", a);

        new[] { b, a with { Table = "t2" }, a with { Column = "c2" }, a with { RowId = "r2" } }
            .Select(wrong => (Action)(() => rig.Cipher.Decrypt(env, wrong)))
            .Should().OnlyContain(act => Throws(act));
    }

    [Fact]
    public void Aad_encoding_is_unambiguous_across_field_boundaries()
    {
        var t = Guid.NewGuid();
        new EncryptionContext(t, "ab", "c", "r").ToAad().Should().NotEqual(new EncryptionContext(t, "a", "bc", "r").ToAad());
        new EncryptionContext(t, "a", "b", "cr").ToAad().Should().NotEqual(new EncryptionContext(t, "a", "bc", "r").ToAad());
    }

    [Fact]
    public void Cross_tenant_property_decrypt_always_fails()
    {
        var rig = NewRig();
        Gen.Select(Gen.String, Gen.Guid, Gen.Guid).Where(t => t.Item2 != t.Item3).Sample((text, ta, tb) =>
        {
            rig.Cipher.Encrypt("prime", Ctx(tb));
            var env = rig.Cipher.Encrypt(text, Ctx(ta));
            Throws(() => rig.Cipher.Decrypt(env, Ctx(tb))).Should().BeTrue();
        }, iter: 100);
    }

    [Fact]
    public void Decrypting_for_a_tenant_without_a_key_throws_and_never_creates_one()
    {
        var rig = NewRig();
        var env = rig.Cipher.Encrypt("x", Ctx());
        var stranger = Guid.NewGuid();
        Throws(() => rig.Cipher.Decrypt(env, Ctx(stranger))).Should().BeTrue();
        rig.Store.GetKeys(stranger).Should().BeEmpty();
    }

    [Fact]
    public void Tampered_envelopes_fail()
    {
        var rig = NewRig();
        var env = rig.Cipher.Encrypt("secret value", Ctx());
        var raw = Convert.FromBase64String(env[5..]);
        for (var i = 0; i < raw.Length; i++)
        {
            var copy = (byte[])raw.Clone();
            copy[i] ^= 0x01;
            var tampered = "e1:1:" + Convert.ToBase64String(copy);
            Throws(() => rig.Cipher.Decrypt(tampered, Ctx())).Should().BeTrue($"byte {i} flipped");
        }

        Throws(() => rig.Cipher.Decrypt("e1:1:AAAA", Ctx())).Should().BeTrue("truncated");
        Throws(() => rig.Cipher.Decrypt("e1:9:" + env[5..], Ctx())).Should().BeTrue("unknown dek version");
        Throws(() => rig.Cipher.Decrypt("plain text", Ctx())).Should().BeTrue("not an envelope");
        Throws(() => rig.Cipher.Decrypt("e1:1:!!notbase64", Ctx())).Should().BeTrue();
    }

    [Fact]
    public void A_wrapped_dek_cannot_be_moved_to_another_tenant()
    {
        var rig = NewRig();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        rig.Cipher.Encrypt("x", Ctx(a));
        var stolen = rig.Store.GetKeys(a).Single();
        rig.Store.Save(stolen with { TenantId = b });
        rig.Keys.ClearCache();
        Throws(() => rig.Cipher.Encrypt("y", Ctx(b)).Length.ToString()).Should().BeTrue();
    }

    [Fact]
    public void Kek_rotation_rewraps_deks_without_touching_ciphertext()
    {
        var store = new InMemoryTenantKeyStore();
        var oldRig = NewRig(store: store);
        var tenant = Guid.NewGuid();
        var env = oldRig.Cipher.Encrypt("kept", Ctx(tenant));
        var oldKekId = oldRig.Store.GetKeys(tenant).Single().Wrapped.KekId;

        var newKek = RandomNumberGenerator.GetBytes(32);
        var provider = new LocalKeyProvider(newKek, [oldRig.Kek]);
        var rotated = new TenantKeyManager(provider, store, new RecordingAuditor(), new FakeTimeProvider(), TimeSpan.FromMinutes(5));
        var cipher = new EnvelopeCipher(rotated);

        cipher.Decrypt(env, Ctx(tenant)).Should().Be("kept", "previous KEK still opens the DEK");
        rotated.Rewrap(tenant).Should().Be(1);
        rotated.Rewrap(tenant).Should().Be(0, "already under the current KEK");
        store.GetKeys(tenant).Single().Wrapped.KekId.Should().Be(provider.CurrentKekId).And.NotBe(oldKekId);

        // Old KEK is no longer needed after the rewrap.
        var retired = new EnvelopeCipher(new TenantKeyManager(new LocalKeyProvider(newKek), store, new RecordingAuditor(), new FakeTimeProvider(), TimeSpan.FromMinutes(5)));
        retired.Decrypt(env, Ctx(tenant)).Should().Be("kept");

        // Without the old KEK and without a rewrap, the DEK is unreachable.
        var stranded = new EnvelopeCipher(new TenantKeyManager(new LocalKeyProvider(RandomNumberGenerator.GetBytes(32)), store, new RecordingAuditor(), new FakeTimeProvider(), TimeSpan.FromMinutes(5)));
        Throws(() => stranded.Decrypt(env, Ctx(tenant))).Should().BeTrue();
    }

    [Fact]
    public void Dek_rotation_keeps_old_ciphertext_readable_and_new_writes_use_the_new_version()
    {
        var rig = NewRig();
        var tenant = Guid.NewGuid();
        var v1 = rig.Cipher.Encrypt("old", Ctx(tenant));
        rig.Keys.RotateDek(tenant).Should().Be(2);
        var v2 = rig.Cipher.Encrypt("new", Ctx(tenant));
        v1.Should().StartWith("e1:1:");
        v2.Should().StartWith("e1:2:");
        rig.Cipher.Decrypt(v1, Ctx(tenant)).Should().Be("old");
        rig.Cipher.Decrypt(v2, Ctx(tenant)).Should().Be("new");
    }

    [Fact]
    public void Blind_index_is_deterministic_per_tenant_and_column_and_survives_dek_rotation()
    {
        var rig = NewRig();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var first = rig.Blind.Compute(a, "merchant", "Acme Corp");
        first.Should().HaveLength(64);
        rig.Blind.Compute(a, "merchant", "  acme corp ").Should().Be(first, "normalized");
        rig.Blind.Compute(b, "merchant", "Acme Corp").Should().NotBe(first, "per-tenant key");
        rig.Blind.Compute(a, "notes", "Acme Corp").Should().NotBe(first, "per-column key");
        rig.Blind.Compute(a, "merchant", "Acme Inc").Should().NotBe(first);
        rig.Keys.RotateDek(a);
        rig.Keys.ClearCache();
        rig.Blind.Compute(a, "merchant", "Acme Corp").Should().Be(first);
    }

    [Fact]
    public void Dek_cache_unwraps_once_per_ttl_window_and_audits_each_unwrap()
    {
        var rig = NewRig(ttl: TimeSpan.FromMinutes(5));
        var tenant = Guid.NewGuid();
        var env = rig.Cipher.Encrypt("x", Ctx(tenant));
        rig.Audit.Events.Should().BeEmpty("creating a key is not an unwrap");

        rig.Keys.ClearCache();
        for (var i = 0; i < 10; i++)
        {
            rig.Cipher.Decrypt(env, Ctx(tenant));
        }

        rig.Audit.Events.Should().ContainSingle().Which.Should().Match<DekUnwrapEvent>(e => e.TenantId == tenant && e.DekVersion == 1);

        rig.Clock.Advance(TimeSpan.FromMinutes(6));
        rig.Cipher.Decrypt(env, Ctx(tenant));
        rig.Audit.Events.Should().HaveCount(2, "the cached DEK expired");
    }

    [Fact]
    public void Local_provider_reads_current_previous_and_file_keys()
    {
        string B64() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        LocalKeyProvider.From(null, null, null).Should().BeNull();
        var current = B64();
        var previous = B64();
        var p = LocalKeyProvider.From(current, previous + ",garbage", null)!;
        var wrapped = new LocalKeyProvider(Convert.FromBase64String(previous)).Wrap(new byte[32], [1]);
        p.Unwrap(wrapped, [1]).Should().Equal(new byte[32]);

        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, [current, previous]);
            var fromFile = LocalKeyProvider.From(null, null, file)!;
            fromFile.CurrentKekId.Should().Be(p.CurrentKekId);
            fromFile.Unwrap(wrapped, [1]).Should().Equal(new byte[32]);
        }
        finally
        {
            File.Delete(file);
        }

        Throws(() => p.Unwrap(wrapped, [2])).Should().BeTrue("wrong AAD");
    }

    [Fact]
    public void Value_converter_round_trips_binds_context_and_can_pass_legacy_plaintext_through()
    {
        var rig = NewRig();
        var ctx = Ctx();
        var strict = EnvelopeValueConverters.ForString(rig.Cipher, () => ctx);
        var stored = (string)strict.ConvertToProvider("hello")!;
        stored.Should().StartWith("e1:");
        strict.ConvertFromProvider(stored).Should().Be("hello");
        Throws(() => strict.ConvertFromProvider("legacy plaintext")).Should().BeTrue();

        var otherRow = EnvelopeValueConverters.ForString(rig.Cipher, () => ctx with { RowId = "row-2" });
        Throws(() => otherRow.ConvertFromProvider(stored)).Should().BeTrue();

        var lenient = EnvelopeValueConverters.ForString(rig.Cipher, () => ctx, allowLegacyPlaintext: true);
        lenient.ConvertFromProvider("legacy plaintext").Should().Be("legacy plaintext");
    }

    [Fact]
    public void Flag_off_registers_nothing_and_flag_on_wires_the_services()
    {
        static IConfiguration Cfg(Dictionary<string, string?> d) => new ConfigurationBuilder().AddInMemoryCollection(d).Build();

        var off = new ServiceCollection().AddTenantEncryption(Cfg([]));
        off.Should().BeEmpty();

        var kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var on = new ServiceCollection();
        on.AddSingleton(TimeProvider.System);
        on.AddSingleton<ITenantKeyStore>(new InMemoryTenantKeyStore());
        on.AddTenantEncryption(Cfg(new() { ["TenantEncryption:Enabled"] = "true", ["TenantEncryption:Kek"] = kek }));
        using var sp = on.BuildServiceProvider();
        var cipher = sp.GetRequiredService<IEnvelopeCipher>();
        cipher.Decrypt(cipher.Encrypt("ok", Ctx()), Ctx()).Should().Be("ok");
        sp.GetRequiredService<IBlindIndexer>().Should().NotBeNull();
        sp.GetRequiredService<ITenantKeyManager>().Should().NotBeNull();

        var missingKek = () => new ServiceCollection().AddTenantEncryption(Cfg(new() { ["TenantEncryption:Enabled"] = "true" }));
        missingKek.Should().Throw<InvalidOperationException>();
    }

    private static bool Throws(Action act)
    {
        try
        {
            act();
            return false;
        }
        catch (CryptographicException)
        {
            return true;
        }
    }
}
