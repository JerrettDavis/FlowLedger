using System.Security.Cryptography;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>
/// File/env backed <see cref="IKeyProvider"/> (ADR 0023 P1): 32-byte KEKs held in process memory, AES-256-GCM key wrap.
/// The current KEK wraps; previous KEKs only unwrap, so rotating the KEK never strands a wrapped DEK. Key ids reuse
/// <see cref="SecretBox.KeyId"/> (first 4 bytes of SHA-256, hex): stable and non-secret.
/// </summary>
internal sealed class LocalKeyProvider : IKeyProvider
{
    private readonly byte[] _current;
    private readonly Dictionary<string, byte[]> _byId = [];

    public LocalKeyProvider(byte[] current, IEnumerable<byte[]>? previous = null)
    {
        if (current is not { Length: 32 })
        {
            throw new ArgumentException("The KEK must be 32 bytes.", nameof(current));
        }

        _current = current;
        CurrentKekId = SecretBox.KeyId(current);
        _byId[CurrentKekId] = current;
        foreach (var key in previous ?? [])
        {
            _byId.TryAdd(SecretBox.KeyId(key), key);
        }
    }

    public string CurrentKekId { get; }

    public WrappedKey Wrap(ReadOnlySpan<byte> dek, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[dek.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(_current, 16);
        gcm.Encrypt(nonce, dek, cipher, tag, aad);
        return new WrappedKey(CurrentKekId, [.. nonce, .. tag, .. cipher]);
    }

    public byte[] Unwrap(WrappedKey wrapped, ReadOnlySpan<byte> aad)
    {
        if (!_byId.TryGetValue(wrapped.KekId, out var kek))
        {
            throw new CryptographicException($"KEK '{wrapped.KekId}' is not available to this provider.");
        }

        var blob = wrapped.Blob;
        if (blob.Length < 28)
        {
            throw new CryptographicException("Wrapped key is truncated.");
        }

        var plain = new byte[blob.Length - 28];
        using var gcm = new AesGcm(kek, 16);
        gcm.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain, aad);
        return plain;
    }

    /// <summary>Builds the provider from base64 settings (current strict, previous lenient: comma/semicolon separated) and an optional key file
    /// (one base64 key per line; the first line is current when no explicit current key is set). Null when no KEK is configured at all.</summary>
    public static LocalKeyProvider? From(string? currentBase64, string? previousBase64, string? keyFile)
    {
        var fileKeys = new List<byte[]>();
        if (!string.IsNullOrWhiteSpace(keyFile) && File.Exists(keyFile))
        {
            foreach (var line in File.ReadAllLines(keyFile))
            {
                if (SecretBox.TryParseKey(line) is { } k)
                {
                    fileKeys.Add(k);
                }
            }
        }

        var current = SecretBox.ParseKey(currentBase64);
        if (current is null && fileKeys.Count > 0)
        {
            current = fileKeys[0];
            fileKeys.RemoveAt(0);
        }

        if (current is null)
        {
            return null;
        }

        var previous = (previousBase64 ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SecretBox.TryParseKey)
            .OfType<byte[]>()
            .Concat(fileKeys);
        return new LocalKeyProvider(current, previous);
    }
}
