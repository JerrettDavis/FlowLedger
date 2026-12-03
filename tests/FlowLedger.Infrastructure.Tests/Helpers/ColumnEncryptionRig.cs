using System.Security.Cryptography;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Tests.Helpers;

/// <summary>
/// ADR 0023 P4 test rig: a real envelope cipher over an in-memory key store (so tests can assert that no key was created) and the three
/// column-encryption interceptors. <see cref="Env"/> switches the whole Infrastructure suite onto it, see <see cref="IntegrationTestFixture"/>.
/// </summary>
internal sealed class ColumnEncryptionRig
{
    /// <summary>Set to <c>1</c> to run the existing database tests with column encryption on (legacy plaintext tolerated).</summary>
    public const string Env = "FLOWLEDGER_TEST_COLUMN_ENCRYPTION";

    private static readonly Lazy<ColumnEncryptionRig> Shared = new(() => new ColumnEncryptionRig(allowLegacyPlaintext: true));

    public ColumnEncryptionRig(bool allowLegacyPlaintext, byte[]? kek = null)
    {
        Store = new InMemoryTenantKeyStore();
        var keys = new TenantKeyManager(new LocalKeyProvider(kek ?? RandomNumberGenerator.GetBytes(32)), Store, new NullDekUnwrapAuditor(), TimeProvider.System, TimeSpan.FromMinutes(5));
        Cipher = new EnvelopeCipher(keys);
        Interceptors = new ColumnEncryptionInterceptors(Cipher, allowLegacyPlaintext);
    }

    public InMemoryTenantKeyStore Store { get; }

    public EnvelopeCipher Cipher { get; }

    public ColumnEncryptionInterceptors Interceptors { get; }

    /// <summary>The process-wide rig used when <see cref="Env"/> is set, or null when the suite runs with the flag off.</summary>
    public static ColumnEncryptionRig? FromEnvironment() =>
        Environment.GetEnvironmentVariable(Env) == "1" ? Shared.Value : null;

    /// <summary>Interceptors over the same cipher (same keys) with the rollback switch: <paramref name="sealWrites"/> false reads envelopes but stores plaintext.</summary>
    public ColumnEncryptionInterceptors InterceptorsWith(bool allowLegacyPlaintext, bool sealWrites) => new(Cipher, allowLegacyPlaintext, sealWrites);

    public DbContextOptionsBuilder<T> Apply<T>(DbContextOptionsBuilder<T> builder)
        where T : DbContext
    {
        builder.AddInterceptors(Interceptors.All);
        return builder;
    }
}
