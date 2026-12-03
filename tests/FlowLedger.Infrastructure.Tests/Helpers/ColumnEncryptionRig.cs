using System.Security.Cryptography;
using FlowLedger.Infrastructure.Encryption;
using FlowLedger.Infrastructure.Encryption.Columns;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FlowLedger.Infrastructure.Tests.Helpers;

/// <summary>
/// ADR 0023 P4 test rig: a real envelope cipher over an in-memory key store (so tests can assert that no key was created) and the three
/// column-encryption interceptors. <see cref="Env"/> switches the whole Infrastructure suite onto it, see <see cref="IntegrationTestFixture"/>.
/// <see cref="TextEnv"/> adds the transaction text group on top (issue #296).
/// </summary>
internal sealed class ColumnEncryptionRig
{
    /// <summary>Set to <c>1</c> to run the existing database tests with column encryption on (legacy plaintext tolerated).</summary>
    public const string Env = "FLOWLEDGER_TEST_COLUMN_ENCRYPTION";

    /// <summary>Set to <c>1</c> to also encrypt the transaction text columns (implies <see cref="Env"/>).</summary>
    public const string TextEnv = "FLOWLEDGER_TEST_TRANSACTION_TEXT";

    private static readonly Lazy<ColumnEncryptionRig> Shared = new(() => new ColumnEncryptionRig(allowLegacyPlaintext: true, groups: TextOn ? EncryptedColumnGroups.All : EncryptedColumnGroups.Core));

    public ColumnEncryptionRig(bool allowLegacyPlaintext, byte[]? kek = null, EncryptedColumnGroups groups = EncryptedColumnGroups.Core)
    {
        Store = new InMemoryTenantKeyStore();
        var keys = new TenantKeyManager(new LocalKeyProvider(kek ?? RandomNumberGenerator.GetBytes(32)), Store, new NullDekUnwrapAuditor(), TimeProvider.System, TimeSpan.FromMinutes(5));
        Cipher = new EnvelopeCipher(keys);
        Groups = groups;
        Interceptors = new ColumnEncryptionInterceptors(Cipher, allowLegacyPlaintext, groups: groups);
    }

    public InMemoryTenantKeyStore Store { get; }

    public EnvelopeCipher Cipher { get; }

    public EncryptedColumnGroups Groups { get; }

    public ColumnEncryptionInterceptors Interceptors { get; }

    private static bool TextOn => Environment.GetEnvironmentVariable(TextEnv) == "1";

    /// <summary>The process-wide rig used when <see cref="Env"/> or <see cref="TextEnv"/> is set, or null when the suite runs with the flags off.</summary>
    public static ColumnEncryptionRig? FromEnvironment() =>
        Environment.GetEnvironmentVariable(Env) == "1" || TextOn ? Shared.Value : null;

    /// <summary>Interceptors over the same cipher (same keys) with the rollback switch: <paramref name="sealWrites"/> false reads envelopes but stores plaintext.</summary>
    public ColumnEncryptionInterceptors InterceptorsWith(bool allowLegacyPlaintext, bool sealWrites, EncryptedColumnGroups? sealGroups = null) => new(Cipher, allowLegacyPlaintext, sealWrites, Groups, sealGroups);

    public DbContextOptionsBuilder<T> Apply<T>(DbContextOptionsBuilder<T> builder)
        where T : DbContext
    {
        builder.AddInterceptors(Interceptors.All);

        // Every rig owns its interceptor instances, and EF builds one internal service provider per distinct set; a suite with dozens of rigs would
        // trip the "more than twenty service providers" error. Production registers the interceptors once as a singleton.
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return builder;
    }
}
