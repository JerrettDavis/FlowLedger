using System.Security.Cryptography;
using System.Text;

namespace FlowLedger.SharedKernel.Encryption;

/// <summary>
/// ADR 0023 (P1): where a ciphertext lives. The AEAD additional authenticated data is derived from it, so a value copied to
/// another tenant, table, column or row fails authentication instead of decrypting.
/// </summary>
/// <param name="TenantId">Owning tenant (also selects the data key).</param>
/// <param name="Table">Table (or entity) name.</param>
/// <param name="Column">Column (or property) name.</param>
/// <param name="RowId">Primary key of the row, in any stable text form (e.g. a Guid in "D" format).</param>
public readonly record struct EncryptionContext(Guid TenantId, string Table, string Column, string RowId)
{
    /// <summary>Unambiguous (length-prefixed) encoding of the four fields, used as GCM AAD.</summary>
    public byte[] ToAad()
    {
        using var ms = new MemoryStream();
        Write(ms, "flowledger.envelope.v1");
        Write(ms, TenantId.ToString("D"));
        Write(ms, Table ?? string.Empty);
        Write(ms, Column ?? string.Empty);
        Write(ms, RowId ?? string.Empty);
        return ms.ToArray();
    }

    private static void Write(MemoryStream ms, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
        ms.Write(len);
        ms.Write(bytes);
    }
}

/// <summary>A data key sealed by a key-encryption key. <paramref name="Blob"/> is provider specific (the local provider uses nonce|tag|ciphertext).</summary>
public sealed record WrappedKey(string KekId, byte[] Blob);

/// <summary>
/// The key-encryption-key boundary. The KEK never leaves the provider: callers hand it a DEK to wrap and a wrapped DEK to
/// unwrap. File/env now; a cloud KMS or Vault Transit implementation later. Synchronous because EF value converters are.
/// </summary>
public interface IKeyProvider
{
    /// <summary>Id of the KEK new wraps use.</summary>
    string CurrentKekId { get; }

    /// <summary>Seals <paramref name="dek"/> under the current KEK, binding <paramref name="aad"/>.</summary>
    WrappedKey Wrap(ReadOnlySpan<byte> dek, ReadOnlySpan<byte> aad);

    /// <summary>Opens a wrapped DEK. Throws <see cref="CryptographicException"/> when the KEK is unknown or the AAD/blob do not authenticate.</summary>
    byte[] Unwrap(WrappedKey wrapped, ReadOnlySpan<byte> aad);
}

/// <summary>
/// Extension point (#314): builds a named <see cref="IKeyProvider"/> from configuration, so a KMS or Vault Transit provider can be added without touching
/// FlowLedger itself. Register an implementation in DI (<c>services.AddSingleton&lt;IKeyProviderFactory, MyFactory&gt;()</c>) and select it with
/// <c>TenantEncryption:Provider = "&lt;Name&gt;"</c>; its settings are the keys under <c>TenantEncryption:ProviderSettings</c>. The built-in file/env provider is
/// <c>local</c> and stays the default. See docs/self-hosting/key-management.md, "Extending the key provider".
/// </summary>
public interface IKeyProviderFactory
{
    /// <summary>The value of <c>TenantEncryption:Provider</c> that selects this factory. Case-insensitive; <c>local</c> is reserved.</summary>
    string Name { get; }

    /// <summary>Builds the provider. Called once per process. Throw <see cref="InvalidOperationException"/> with an actionable message when the settings are incomplete.</summary>
    /// <param name="settings"><c>TenantEncryption:ProviderSettings:*</c> flattened to colon-separated keys relative to that section.</param>
    IKeyProvider Create(IReadOnlyDictionary<string, string?> settings);
}

/// <summary>One stored, wrapped data key of a tenant. Versions start at 1; older versions stay readable after <see cref="ITenantKeyManager.RotateDek"/>.</summary>
public sealed record TenantKeyRecord(Guid TenantId, int Version, WrappedKey Wrapped, DateTimeOffset CreatedUtc);

/// <summary>Persistence of wrapped tenant DEKs (the P2 directory store implements this; P1 ships an in-memory one for tests/dev).</summary>
public interface ITenantKeyStore
{
    /// <summary>All versions for the tenant, any order. Empty when the tenant has no key.</summary>
    IReadOnlyList<TenantKeyRecord> GetKeys(Guid tenantId);

    /// <summary>Inserts a new version or replaces the wrapped blob of an existing one (rewrap).</summary>
    void Save(TenantKeyRecord record);
}

/// <summary>Key lifecycle operations.</summary>
public interface ITenantKeyManager
{
    /// <summary>Re-wraps every DEK version of the tenant under the provider's current KEK (KEK rotation). Returns how many were rewritten.</summary>
    int Rewrap(Guid tenantId);

    /// <summary>Creates a new DEK version for the tenant (new writes use it; old ciphertext stays readable). Returns the new version.</summary>
    int RotateDek(Guid tenantId);
}

/// <summary>Thrown when an envelope cannot be opened: tampered, wrong AAD context, wrong tenant, or unknown key version.</summary>
public sealed class EnvelopeDecryptionException : CryptographicException
{
    public EnvelopeDecryptionException(string message) : base(message) { }

    public EnvelopeDecryptionException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>AES-256-GCM encryption under the tenant's DEK with AAD bound to an <see cref="EncryptionContext"/>.</summary>
public interface IEnvelopeCipher
{
    /// <summary>True when the text has the envelope shape (<c>e1:{dekVersion}:base64</c>); says nothing about validity.</summary>
    bool IsEnvelope(string? value);

    /// <summary>Seals text under the tenant's current DEK (created on first use).</summary>
    string Encrypt(string plaintext, EncryptionContext context);

    /// <summary>Opens an envelope. Throws <see cref="EnvelopeDecryptionException"/> on any failure; never returns wrong data.</summary>
    string Decrypt(string envelope, EncryptionContext context);

    /// <summary>Byte form of <see cref="Encrypt(string, EncryptionContext)"/> (the envelope text is still the transport form).</summary>
    string EncryptBytes(ReadOnlySpan<byte> plaintext, EncryptionContext context);

    /// <summary>Byte form of <see cref="Decrypt"/>.</summary>
    byte[] DecryptBytes(string envelope, EncryptionContext context);
}

/// <summary>Deterministic, per-tenant keyed index (HMAC-SHA-256) for exact-match lookups on encrypted columns.</summary>
public interface IBlindIndexer
{
    /// <summary>Lower-case hex HMAC of the normalized value. Stable across DEK rotation; differs per tenant and per column.</summary>
    string Compute(Guid tenantId, string column, string value);

    /// <summary>
    /// Same keyed hash over the value exactly as given: no Unicode normalization, trimming or case folding. For values whose identity is
    /// case sensitive (provider transaction ids) or already normalized by the caller (the transaction fingerprint). Not interchangeable with <see cref="Compute"/>.
    /// </summary>
    string ComputeExact(Guid tenantId, string column, string value);
}

/// <summary>A tenant DEK was unwrapped by the KEK (cache miss). One event per KEK touch, never per row.</summary>
public sealed record DekUnwrapEvent(Guid TenantId, int DekVersion, string KekId, DateTimeOffset OccurredUtc);

/// <summary>Audit hook for DEK unwraps (ADR 0023 operational requirement).</summary>
public interface IDekUnwrapAuditor
{
    void Unwrapped(DekUnwrapEvent unwrap);
}
