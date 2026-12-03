using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FlowLedger.Application.Abstractions;

namespace FlowLedger.Application.Tests.Fakes;

/// <summary>
/// Stand-in for the Infrastructure blind fingerprint protector: a per-tenant SHA-256 in the same stored shapes (<c>b1:</c>, <c>b1p:</c>).
/// <see cref="Env"/> runs the whole Application suite with it as the default protector, like the Infrastructure and Api suites do with the real one.
/// </summary>
internal sealed class FakeBlindFingerprintProtector(bool writeBlind) : IFingerprintProtector
{
    public const string Env = "FLOWLEDGER_TEST_BLIND_FINGERPRINT";

    public string Stored(Guid tenantId, string rawFingerprint) => writeBlind ? Blind(tenantId, rawFingerprint) : rawFingerprint;

    public IReadOnlyList<string> Forms(Guid tenantId, string rawFingerprint)
    {
        var blind = Blind(tenantId, rawFingerprint);
        return writeBlind ? [blind, rawFingerprint] : [rawFingerprint, blind];
    }

    public static string Blind(Guid tenantId, string raw)
    {
        if (raw.StartsWith("b1:", StringComparison.Ordinal) || raw.StartsWith("b1p:", StringComparison.Ordinal))
        {
            return raw;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId.ToString("D") + "|" + raw))).ToLowerInvariant();
        return (raw.StartsWith("pid:", StringComparison.Ordinal) ? "b1p:" : "b1:") + hash;
    }

    [ModuleInitializer]
    internal static void Init()
    {
        if (Environment.GetEnvironmentVariable(Env) == "1")
        {
            FingerprintProtectorDefault.Current = new FakeBlindFingerprintProtector(writeBlind: true);
        }
    }
}
