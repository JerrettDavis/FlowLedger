using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>
/// <see cref="IEnvelopeCipher"/> (ADR 0023 P1). Envelope text is <c>"e1:{dekVersion}:" + base64(nonce|tag|ciphertext)</c>: AES-256-GCM,
/// 96-bit random nonce, key = the tenant's DEK at that version, AAD = <see cref="EncryptionContext.ToAad"/>. Distinct from the
/// <see cref="DataSafety.SecretBox"/> v1/v2 formats (which stay in force for provider credentials until P4).
/// </summary>
internal sealed class EnvelopeCipher(TenantKeyManager keys) : IEnvelopeCipher
{
    internal const string Prefix = "e1:";

    public bool IsEnvelope(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Encrypt(string plaintext, EncryptionContext context)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return EncryptBytes(Encoding.UTF8.GetBytes(plaintext), context);
    }

    public string Decrypt(string envelope, EncryptionContext context) => Encoding.UTF8.GetString(DecryptBytes(envelope, context));

    public string EncryptBytes(ReadOnlySpan<byte> plaintext, EncryptionContext context)
    {
        var (version, key) = keys.Current(context.TenantId);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plaintext, cipher, tag, context.ToAad());
        return $"{Prefix}{version.ToString(CultureInfo.InvariantCulture)}:" + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    public byte[] DecryptBytes(string envelope, EncryptionContext context)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var parts = envelope.Split(':', 3);
        if (parts.Length != 3 || parts[0] != "e1" || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            throw new EnvelopeDecryptionException("Not an envelope.");
        }

        var key = keys.Get(context.TenantId, version);
        try
        {
            var raw = Convert.FromBase64String(parts[2]);
            if (raw.Length < 28)
            {
                throw new EnvelopeDecryptionException("Envelope is truncated.");
            }

            var plain = new byte[raw.Length - 28];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(28), raw.AsSpan(12, 16), plain, context.ToAad());
            return plain;
        }
        catch (Exception ex) when (ex is CryptographicException and not EnvelopeDecryptionException or FormatException or ArgumentException)
        {
            // Deliberately uniform: tamper, wrong tenant/table/column/row all look the same to the caller.
            throw new EnvelopeDecryptionException("The value could not be authenticated for this context.", ex);
        }
    }
}

/// <summary>
/// <see cref="IBlindIndexer"/>: HMAC-SHA-256 keyed by HKDF(tenant index root, "flowledger.blindindex.v1|column"). Values are normalized
/// (NFKC, trimmed, upper-invariant) so lookups are case/whitespace tolerant; the plaintext is never stored.
/// </summary>
internal sealed class BlindIndexer(TenantKeyManager keys, IIndexSaltSource? salts = null) : IBlindIndexer
{
    public string Compute(Guid tenantId, string column, string value)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        var normalized = value.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        return Hash(tenantId, column, normalized);
    }

    public string ComputeExact(Guid tenantId, string column, string value)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        return Hash(tenantId, column, value);
    }

    private string Hash(Guid tenantId, string column, string text)
    {
        var root = keys.IndexRoot(tenantId);
        var indexKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 32, salt: (salts?.SaltFor(tenantId) ?? tenantId).ToByteArray(), info: Encoding.UTF8.GetBytes("flowledger.blindindex.v1|" + column));
        return Convert.ToHexString(HMACSHA256.HashData(indexKey, Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

/// <summary>
/// The id that salts a tenant's blind index key (issue #315). Normally the tenant's own id; after the ledger id re-key it is the id the stored one way hashes were
/// computed with, so fingerprints keep matching. Implemented by the directory (<see cref="TenantDirectory.LedgerIdentityCache"/>).
/// </summary>
internal interface IIndexSaltSource
{
    Guid SaltFor(Guid ledgerTenantId);
}
