using System.Security.Cryptography;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Encryption;
using FluentAssertions;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>Issue #338 (a): KEK generation is idempotent and an escrowed copy is proven by unwrapping real wrapped data keys with that copy alone.</summary>
public sealed class KekEscrowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kek-escrow-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static WrappedDekRow Wrap(LocalKeyProvider provider, Guid tenant, int version)
    {
        var wrapped = provider.Wrap(RandomNumberGenerator.GetBytes(32), TenantKeyManager.WrapAad(tenant, version));
        return new WrappedDekRow(tenant, version, wrapped.KekId, wrapped.Blob);
    }

    [Fact]
    public void Generate_creates_a_valid_key_once_and_never_overwrites()
    {
        var path = Path.Combine(_dir, "kek.txt");

        var first = KekEscrow.Generate(path);
        var before = File.ReadAllText(path);
        var second = KekEscrow.Generate(path);

        first.Created.Should().BeTrue();
        second.Created.Should().BeFalse();
        second.KekId.Should().Be(first.KekId);
        File.ReadAllText(path).Should().Be(before);
        KekEscrow.ReadFirstKey(path).Should().HaveCount(32);
        SecretBox.KeyId(KekEscrow.ReadFirstKey(path)!).Should().Be(first.KekId);
    }

    [Fact]
    public void Generate_refuses_to_overwrite_a_file_that_is_not_a_key()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(path, "not a key");

        var act = () => KekEscrow.Generate(path);

        act.Should().Throw<InvalidOperationException>();
        File.ReadAllText(path).Should().Be("not a key");
    }

    [Fact]
    public void An_escrowed_copy_alone_unwraps_the_data_keys_it_wrapped()
    {
        var path = Path.Combine(_dir, "kek.txt");
        KekEscrow.Generate(path);
        var live = new LocalKeyProvider(KekEscrow.ReadFirstKey(path)!);
        var rows = new[] { Wrap(live, Guid.NewGuid(), 1), Wrap(live, Guid.NewGuid(), 2) };

        var report = KekEscrow.Check(KekEscrow.ReadFirstKey(path)!, live.CurrentKekId, rows);

        report.Proven.Should().BeTrue();
        report.Unwrapped.Should().Be(2);
    }

    [Fact]
    public void A_different_key_is_not_proven()
    {
        var live = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        var rows = new[] { Wrap(live, Guid.NewGuid(), 1) };

        var report = KekEscrow.Check(RandomNumberGenerator.GetBytes(32), live.CurrentKekId, rows);

        report.Proven.Should().BeFalse();
        report.MatchesCurrentKek.Should().BeFalse();
        report.OnOtherKek.Should().Be(1);
    }

    [Fact]
    public void Data_keys_still_on_a_previous_kek_block_the_proof()
    {
        var previous = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        var current = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32), [RandomNumberGenerator.GetBytes(32)]);
        var rows = new[] { Wrap(current, Guid.NewGuid(), 1), Wrap(previous, Guid.NewGuid(), 1) };
        var escrow = RandomNumberGenerator.GetBytes(32);

        var report = KekEscrow.Check(escrow, current.CurrentKekId, rows);

        report.Proven.Should().BeFalse();
    }

    [Fact]
    public void A_corrupted_wrapped_key_under_the_matching_id_is_reported_as_a_failure()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var live = new LocalKeyProvider(key);
        var row = Wrap(live, Guid.NewGuid(), 1);
        row.Blob[^1] ^= 0xFF;

        var report = KekEscrow.Check(key, live.CurrentKekId, [row]);

        report.Proven.Should().BeFalse();
        report.Failures.Should().HaveCount(1);
    }

    [Fact]
    public void A_data_key_bound_to_another_tenant_does_not_unwrap_under_a_swapped_identity()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var live = new LocalKeyProvider(key);
        var row = Wrap(live, Guid.NewGuid(), 1);

        var report = KekEscrow.Check(key, live.CurrentKekId, [row with { LedgerTenantId = Guid.NewGuid() }]);

        report.Failures.Should().HaveCount(1, "the wrap is bound to tenant and version");
    }
}
