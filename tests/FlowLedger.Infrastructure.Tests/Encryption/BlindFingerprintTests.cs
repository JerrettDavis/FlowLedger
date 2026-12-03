using FlowLedger.Application.Abstractions;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Infrastructure.Encryption.Columns;
using FlowLedger.Infrastructure.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>ADR 0023 P4 follow-up, no database: the keyed fingerprint, the rollout stages and the registration rules.</summary>
public sealed class BlindFingerprintTests
{
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();
    private static readonly AccountId Account = AccountId.From(Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private static readonly DateOnly Day = new(2026, 11, 10);

    private static string Raw(string description, string? providerId = null, int occurrence = 0) =>
        TransactionFingerprint.FromRawDescription(Account, Day, 42.5m, description, providerId, occurrence).Value;

    [Fact]
    public void The_same_fingerprint_hashes_to_the_same_value_for_a_tenant_and_to_a_different_one_for_another_tenant()
    {
        var rig = new BlindFingerprintRig();
        var raw = Raw("Coffee Shop");

        var a1 = BlindFingerprint.Of(rig.Indexer, TenantA, raw);
        var a2 = BlindFingerprint.Of(rig.Indexer, TenantA, raw);
        var b = BlindFingerprint.Of(rig.Indexer, TenantB, raw);

        a1.Should().Be(a2, "dedupe needs equality");
        b.Should().NotBe(a1, "each tenant has its own index key, so a value cannot be matched across tenants");
        a1.Should().StartWith("b1:").And.HaveLength(3 + 64);
    }

    [Fact]
    public void The_blind_value_does_not_contain_the_description_and_a_different_description_gives_a_different_value()
    {
        var rig = new BlindFingerprintRig();

        var coffee = BlindFingerprint.Of(rig.Indexer, TenantA, Raw("Coffee Shop"));

        coffee.Should().NotContainEquivalentOf("COFFEE").And.NotContain("42.5").And.NotContain("|");
        BlindFingerprint.Of(rig.Indexer, TenantA, Raw("Tea Shop")).Should().NotBe(coffee);
        BlindFingerprint.Of(rig.Indexer, TenantA, Raw("Coffee Shop", occurrence: 1)).Should().NotBe(coffee, "the occurrence suffix of a genuine repeat survives hashing");
    }

    [Fact]
    public void Provider_anchored_fingerprints_keep_a_distinct_prefix_and_are_case_sensitive()
    {
        var rig = new BlindFingerprintRig();

        var upper = BlindFingerprint.Of(rig.Indexer, TenantA, Raw("x", providerId: "TXN-AbC"));
        var lower = BlindFingerprint.Of(rig.Indexer, TenantA, Raw("x", providerId: "txn-abc"));

        upper.Should().StartWith("b1p:");
        lower.Should().NotBe(upper, "provider ids are case sensitive; the exact hash must not fold them (that would drop a real transaction as a duplicate)");
        TransactionFingerprint.FromStored(upper).IsProviderAnchored.Should().BeTrue();
        TransactionFingerprint.FromStored(upper).IsBlind.Should().BeTrue();
        TransactionFingerprint.FromStored(BlindFingerprint.Of(rig.Indexer, TenantA, Raw("Coffee"))).IsProviderAnchored.Should().BeFalse();
    }

    [Fact]
    public void Hashing_is_idempotent_on_a_value_that_is_already_blind()
    {
        var rig = new BlindFingerprintRig();
        var once = BlindFingerprint.Of(rig.Indexer, TenantA, Raw("Coffee"));

        BlindFingerprint.Of(rig.Indexer, TenantA, once).Should().Be(once);
    }

    [Fact]
    public void The_value_object_recognises_clear_provider_anchored_fingerprints_too()
    {
        TransactionFingerprint.FromRawDescription(Account, Day, 1m, "x", "tx-1").IsProviderAnchored.Should().BeTrue();
        TransactionFingerprint.FromRawDescription(Account, Day, 1m, "x").IsProviderAnchored.Should().BeFalse();
        TransactionFingerprint.FromRawDescription(Account, Day, 1m, "x").IsBlind.Should().BeFalse();
        FluentActions.Invoking(() => TransactionFingerprint.FromStored(" ")).Should().Throw<Exception>();
    }

    [Fact]
    public void Each_rollout_stage_stores_and_matches_the_forms_it_should()
    {
        var rig = new BlindFingerprintRig();
        var raw = Raw("Coffee Shop");
        var blind = BlindFingerprint.Of(rig.Indexer, TenantA, raw);

        var readBoth = rig.Protector(BlindFingerprintMode.ReadBoth);
        readBoth.Stored(TenantA, raw).Should().Be(raw, "stage 1 still writes the clear value so every instance can read it");
        readBoth.Forms(TenantA, raw).Should().Equal(raw, blind);

        var writeBlind = rig.Protector(BlindFingerprintMode.WriteBlind);
        writeBlind.Stored(TenantA, raw).Should().Be(blind);
        writeBlind.Forms(TenantA, raw).Should().Equal(blind, raw);
        writeBlind.Forms(TenantA, blind).Should().Equal(blind);
        writeBlind.Stored(TenantA, blind).Should().Be(blind);

        PassthroughFingerprintProtector.Instance.Stored(TenantA, raw).Should().Be(raw);
        PassthroughFingerprintProtector.Instance.Forms(TenantA, raw).Should().Equal(raw);
    }

    [Fact]
    public void The_off_stage_computes_no_hash_and_creates_no_key()
    {
        var rig = new BlindFingerprintRig();

        // Off is the identity protector: nothing here can reach the key store.
        PassthroughFingerprintProtector.Instance.Forms(TenantA, Raw("Coffee"));

        rig.Store.GetKeys(TenantA).Should().BeEmpty();
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddBlindFingerprint(config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Registration_defaults_to_the_identity_and_registers_no_backfill()
    {
        var sp = Build([]);

        sp.GetRequiredService<IFingerprintProtector>().Should().BeSameAs(PassthroughFingerprintProtector.Instance);
        sp.GetService<BlindFingerprintBackfill>().Should().BeNull();
    }

    [Theory]
    [InlineData("TenantProtection:BlindFingerprint")]
    [InlineData("TenantProtection:BlindFingerprintRead")]
    public void Registration_refuses_to_start_without_the_envelope_cipher(string flag)
    {
        var act = () => Build(new() { [flag] = "true" });

        act.Should().Throw<InvalidOperationException>().WithMessage("*TenantEncryption:Enabled*");
    }

    [Theory]
    [InlineData("TenantProtection:BlindFingerprint", "WriteBlind")]
    [InlineData("TenantProtection:BlindFingerprintRead", "ReadBoth")]
    public void The_two_switches_map_to_the_two_stages_and_the_write_switch_wins(string flag, string stage)
    {
        var expected = Enum.Parse<BlindFingerprintMode>(stage);
        BlindFingerprintSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [flag] = "true" }).Build()).Mode.Should().Be(expected);
        BlindFingerprintSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TenantProtection:BlindFingerprint"] = "true",
            ["TenantProtection:BlindFingerprintRead"] = "true",
        }).Build()).Mode.Should().Be(BlindFingerprintMode.WriteBlind);
        BlindFingerprintSettings.From(new ConfigurationBuilder().Build()).Mode.Should().Be(BlindFingerprintMode.Off);
    }
}
