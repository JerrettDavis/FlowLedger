using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using FlowLedger.Application.Abstractions;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;

namespace FlowLedger.Infrastructure.Tests.Helpers;

/// <summary>
/// ADR 0023 P4 follow-up test rig: a real blind indexer over an in-memory key store (so tests can assert that no key was created) and the
/// protector for each rollout stage. <see cref="Env"/> makes the real one the default of every directly constructed sync service, so the whole
/// Infrastructure suite runs with the blind fingerprint on.
/// </summary>
internal sealed class BlindFingerprintRig
{
    /// <summary>Set to <c>1</c> to run the existing database tests with the blind fingerprint on.</summary>
    public const string Env = "FLOWLEDGER_TEST_BLIND_FINGERPRINT";

    public BlindFingerprintRig(byte[]? kek = null)
    {
        Store = new InMemoryTenantKeyStore();
        var keys = new TenantKeyManager(new LocalKeyProvider(kek ?? RandomNumberGenerator.GetBytes(32)), Store, new NullDekUnwrapAuditor(), TimeProvider.System, TimeSpan.FromMinutes(5));
        Indexer = new BlindIndexer(keys);
    }

    public InMemoryTenantKeyStore Store { get; }

    public BlindIndexer Indexer { get; }

    public IFingerprintProtector Protector(BlindFingerprintMode mode) => new BlindFingerprintProtector(Indexer, mode);

    [ModuleInitializer]
    internal static void Init()
    {
        if (Environment.GetEnvironmentVariable(Env) == "1")
        {
            FingerprintProtectorDefault.Current = new BlindFingerprintRig().Protector(BlindFingerprintMode.WriteBlind);
        }
    }
}
