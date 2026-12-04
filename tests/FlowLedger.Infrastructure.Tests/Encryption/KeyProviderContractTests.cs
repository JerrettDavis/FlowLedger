using System.Security.Cryptography;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.SharedKernel.Encryption;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Infrastructure.Tests.Encryption;

/// <summary>
/// The behavioural contract every <see cref="IKeyProvider"/> must meet (#314). A new provider (Vault Transit, a cloud KMS) is accepted when a subclass of this
/// class passes against it: supply the three factory methods and nothing else. <see cref="LocalKeyProviderContractTests"/> is the reference.
/// </summary>
public abstract class KeyProviderContractTests
{
    /// <summary>A provider whose current KEK is K1.</summary>
    protected abstract IKeyProvider CreateProvider();

    /// <summary>A second instance over the SAME key material as <see cref="CreateProvider"/> (a restart, another replica).</summary>
    protected abstract IKeyProvider CreateSameKeyProvider();

    /// <summary>A provider whose current KEK is K2, with K1 still available to unwrap (a rotated provider).</summary>
    protected abstract IKeyProvider CreateRotatedProvider();

    /// <summary>A provider that has never seen K1 (an unrelated KEK).</summary>
    protected abstract IKeyProvider CreateUnrelatedProvider();

    private static readonly byte[] Aad = "tenant|v1"u8.ToArray();

    [Fact]
    public void Wrap_then_unwrap_returns_the_data_key_and_records_the_current_kek_id()
    {
        var provider = CreateProvider();
        var dek = RandomNumberGenerator.GetBytes(32);

        var wrapped = provider.Wrap(dek, Aad);

        provider.CurrentKekId.Should().NotBeNullOrWhiteSpace();
        wrapped.KekId.Should().Be(provider.CurrentKekId);
        Convert.ToHexString(wrapped.Blob).Should().NotContain(Convert.ToHexString(dek), "the wrapped blob must not carry the data key in the clear");
        provider.Unwrap(wrapped, Aad).Should().Equal(dek);
    }

    [Fact]
    public void The_kek_id_is_stable_across_instances_over_the_same_key()
    {
        CreateSameKeyProvider().CurrentKekId.Should().Be(CreateProvider().CurrentKekId);
    }

    [Fact]
    public void A_restarted_instance_unwraps_what_another_wrapped()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrapped = CreateProvider().Wrap(dek, Aad);

        CreateSameKeyProvider().Unwrap(wrapped, Aad).Should().Equal(dek);
    }

    [Fact]
    public void Wrapping_the_same_key_twice_does_not_produce_the_same_blob()
    {
        var provider = CreateProvider();
        var dek = RandomNumberGenerator.GetBytes(32);

        provider.Wrap(dek, Aad).Blob.Should().NotEqual(provider.Wrap(dek, Aad).Blob, "wraps must be randomised");
    }

    [Fact]
    public void Different_additional_data_does_not_authenticate()
    {
        var provider = CreateProvider();
        var wrapped = provider.Wrap(RandomNumberGenerator.GetBytes(32), Aad);

        var open = () => provider.Unwrap(wrapped, "tenant|v2"u8);

        open.Should().Throw<CryptographicException>("the wrap is bound to the tenant and version it was made for");
    }

    [Fact]
    public void A_tampered_blob_does_not_authenticate()
    {
        var provider = CreateProvider();
        var wrapped = provider.Wrap(RandomNumberGenerator.GetBytes(32), Aad);
        var tampered = wrapped.Blob.ToArray();
        tampered[^1] ^= 0x01;

        var open = () => provider.Unwrap(wrapped with { Blob = tampered }, Aad);

        open.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void A_wrap_made_under_an_unknown_kek_is_refused_with_a_cryptographic_exception()
    {
        var wrapped = CreateProvider().Wrap(RandomNumberGenerator.GetBytes(32), Aad);

        var open = () => CreateUnrelatedProvider().Unwrap(wrapped, Aad);

        open.Should().Throw<CryptographicException>("callers (key rotation, the unwrap cache) handle exactly this type");
    }

    [Fact]
    public void After_a_rotation_new_wraps_use_the_new_kek_and_old_wraps_still_open()
    {
        var before = CreateProvider();
        var rotated = CreateRotatedProvider();
        var dek = RandomNumberGenerator.GetBytes(32);
        var old = before.Wrap(dek, Aad);

        rotated.CurrentKekId.Should().NotBe(before.CurrentKekId);
        rotated.Unwrap(old, Aad).Should().Equal(dek, "previous KEKs must keep unwrapping or rotation would strand data keys");
        rotated.Wrap(dek, Aad).KekId.Should().Be(rotated.CurrentKekId);
    }

    [Fact]
    public async Task The_provider_is_safe_to_use_from_many_threads()
    {
        var provider = CreateProvider();
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            var dek = RandomNumberGenerator.GetBytes(32);
            provider.Unwrap(provider.Wrap(dek, Aad), Aad).Should().Equal(dek);
        }));

        await Task.WhenAll(tasks);
    }
}

/// <summary>The reference run of the contract: the built-in file/env provider.</summary>
public sealed class LocalKeyProviderContractTests : KeyProviderContractTests
{
    private static readonly byte[] K1 = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] K2 = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] K3 = RandomNumberGenerator.GetBytes(32);

    protected override IKeyProvider CreateProvider() => new LocalKeyProvider(K1);

    protected override IKeyProvider CreateSameKeyProvider() => new LocalKeyProvider(K1);

    protected override IKeyProvider CreateRotatedProvider() => new LocalKeyProvider(K2, [K1]);

    protected override IKeyProvider CreateUnrelatedProvider() => new LocalKeyProvider(K3);
}

/// <summary>#314: how a provider is selected and wired.</summary>
public sealed class KeyProviderSelectionTests
{
    private sealed class FakeFactory(string name, IKeyProvider provider) : IKeyProviderFactory
    {
        public IReadOnlyDictionary<string, string?>? Seen { get; private set; }

        public string Name => name;

        public IKeyProvider Create(IReadOnlyDictionary<string, string?> settings)
        {
            Seen = settings;
            return provider;
        }
    }

    private sealed class BrokenProvider : IKeyProvider
    {
        public string CurrentKekId => "broken";

        public WrappedKey Wrap(ReadOnlySpan<byte> dek, ReadOnlySpan<byte> aad) => new("broken", [1, 2, 3]);

        public byte[] Unwrap(WrappedKey wrapped, ReadOnlySpan<byte> aad) => throw new CryptographicException("kms unreachable");
    }

    private static IConfiguration Config(params (string, string)[] extra) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["TenantEncryption:Enabled"] = "true", ["TenantEncryption:Kek"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
            .Concat(extra.Select(e => new KeyValuePair<string, string?>(e.Item1, e.Item2)))).Build();

    [Fact]
    public void The_default_provider_is_the_local_file_or_env_kek()
    {
        var services = new ServiceCollection().AddTenantEncryption(Config());

        services.BuildServiceProvider().GetRequiredService<IKeyProvider>().Should().BeOfType<LocalKeyProvider>();
        services.Should().NotContain(d => d.ServiceType == typeof(IHostedService), "the startup self-test is only for a custom provider");
    }

    [Fact]
    public void A_named_factory_builds_the_provider_with_its_settings_and_it_is_self_tested_at_startup()
    {
        var local = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        var factory = new FakeFactory("Vault", local);
        var services = new ServiceCollection()
            .AddSingleton<IKeyProviderFactory>(factory)
            .AddTenantEncryption(Config(("TenantEncryption:Provider", "vault"), ("TenantEncryption:ProviderSettings:Address", "https://vault.example"), ("TenantEncryption:ProviderSettings:Auth:Role", "flowledger")));
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IKeyProvider>().Should().BeSameAs(local);

        factory.Seen.Should().NotBeNull();
        factory.Seen!["Address"].Should().Be("https://vault.example");
        factory.Seen["Auth:Role"].Should().Be("flowledger");
        sp.GetServices<IHostedService>().Should().ContainSingle(s => s is KeyProviderSelfTestService);
    }

    [Fact]
    public void A_provider_name_with_no_registered_factory_fails_with_the_registered_names()
    {
        using var sp = new ServiceCollection()
            .AddSingleton<IKeyProviderFactory>(new FakeFactory("other", new LocalKeyProvider(RandomNumberGenerator.GetBytes(32))))
            .AddTenantEncryption(Config(("TenantEncryption:Provider", "vault")))
            .BuildServiceProvider();

        var act = () => sp.GetRequiredService<IKeyProvider>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*'vault'*registered: other*");
    }

    [Fact]
    public void Two_factories_with_the_same_name_are_refused()
    {
        var local = new LocalKeyProvider(RandomNumberGenerator.GetBytes(32));
        using var sp = new ServiceCollection()
            .AddSingleton<IKeyProviderFactory>(new FakeFactory("vault", local))
            .AddSingleton<IKeyProviderFactory>(new FakeFactory("VAULT", local))
            .AddTenantEncryption(Config(("TenantEncryption:Provider", "vault")))
            .BuildServiceProvider();

        var act = () => sp.GetRequiredService<IKeyProvider>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*unique*");
    }

    [Fact]
    public async Task The_startup_self_test_stops_the_host_when_the_provider_cannot_unwrap_what_it_wrapped()
    {
        var act = async () => await new KeyProviderSelfTestService(new BrokenProvider()).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task The_startup_self_test_passes_for_a_working_provider()
    {
        var act = async () => await new KeyProviderSelfTestService(new LocalKeyProvider(RandomNumberGenerator.GetBytes(32))).StartAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}
