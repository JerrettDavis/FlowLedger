using System.Security.Cryptography;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.SharedKernel.Encryption;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>What an escrow read-back proved. <see cref="Proven"/> is the only "safe to rely on this copy" answer.</summary>
/// <param name="EscrowKekId">Id of the key in the escrow copy (first 4 bytes of SHA-256, hex).</param>
/// <param name="CurrentKekId">Id of the KEK this host runs with, or null when it could not be determined.</param>
/// <param name="KeysTotal">Wrapped data keys examined.</param>
/// <param name="Unwrapped">Data keys the escrow copy alone unwrapped.</param>
/// <param name="OnOtherKek">Data keys wrapped by a KEK that is not the escrow copy (a previous KEK that must be escrowed too).</param>
/// <param name="Failures">Data keys wrapped under the escrow KEK id that nevertheless failed to unwrap.</param>
internal sealed record KekEscrowReport(string EscrowKekId, string? CurrentKekId, int KeysTotal, int Unwrapped, int OnOtherKek, IReadOnlyList<string> Failures)
{
    public bool MatchesCurrentKek => CurrentKekId is not null && string.Equals(EscrowKekId, CurrentKekId, StringComparison.Ordinal);

    /// <summary>The copy is the running KEK and every data key it wraps opens with it alone. Keys on another KEK are reported, not hidden: they block.</summary>
    public bool Proven => MatchesCurrentKek && Failures.Count == 0 && OnOtherKek == 0;
}

/// <summary>One wrapped data key as the directory stores it.</summary>
internal sealed record WrappedDekRow(Guid LedgerTenantId, int Version, string KekId, byte[] Blob);

/// <summary>
/// KEK generation and escrow read-back (issue #338 a). The key is written to an operator-chosen file that is created exclusively (never overwritten: a second
/// run is a no-op that reports the existing id), and the check proves an escrowed copy by building a key provider from that copy ALONE and unwrapping real
/// wrapped data keys with it. Nothing here prints or logs key material.
/// </summary>
internal static class KekEscrow
{
    /// <summary>Generates a KEK into <paramref name="path"/>. Idempotent: when the file already holds a valid key it is left untouched.</summary>
    /// <returns>The key id, and whether this call created the file.</returns>
    public static (string KekId, bool Created) Generate(string path)
    {
        if (File.Exists(path))
        {
            var existing = ReadFirstKey(path) ?? throw new InvalidOperationException($"'{path}' exists but holds no valid KEK; refusing to overwrite it.");
            return (SecretBox.KeyId(existing), false);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.WriteLine(Convert.ToBase64String(key));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return (SecretBox.KeyId(key), true);
    }

    /// <summary>The first valid key in the file (the same rule as <c>TenantEncryption:KekFile</c>), or null.</summary>
    public static byte[]? ReadFirstKey(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            if (SecretBox.TryParseKey(line) is { } key)
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>Every valid key in the file, in order (a rotated escrow file holds the current key first, then the previous ones).</summary>
    public static IReadOnlyList<byte[]> ReadAllKeys(string path) =>
        File.Exists(path) ? [.. File.ReadAllLines(path).Select(SecretBox.TryParseKey).OfType<byte[]>()] : [];

    /// <summary>Proves the escrow key: a provider built from it alone must open every wrapped data key that names its id.</summary>
    public static KekEscrowReport Check(byte[] escrowKey, string? currentKekId, IEnumerable<WrappedDekRow> rows)
    {
        var provider = new LocalKeyProvider(escrowKey);
        var failures = new List<string>();
        int total = 0, unwrapped = 0, other = 0;
        foreach (var row in rows)
        {
            total++;
            if (!string.Equals(row.KekId, provider.CurrentKekId, StringComparison.Ordinal))
            {
                other++;
                continue;
            }

            try
            {
                provider.Unwrap(new WrappedKey(row.KekId, row.Blob), TenantKeyManager.WrapAad(row.LedgerTenantId, row.Version)).AsSpan().Clear();
                unwrapped++;
            }
            catch (CryptographicException)
            {
                failures.Add($"{row.LedgerTenantId:D} v{row.Version}");
            }
        }

        return new KekEscrowReport(provider.CurrentKekId, currentKekId, total, unwrapped, other, failures);
    }
}
