using System.Security.Cryptography;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>
/// Chooses the <see cref="IKeyProvider"/> (#314). <c>TenantEncryption:Provider</c> defaults to <c>local</c> (the file/env KEK, no new dependency); any other
/// value must name an <see cref="IKeyProviderFactory"/> registered in DI. No cloud provider ships with FlowLedger.
/// </summary>
internal static class KeyProviderSelection
{
    public const string LocalName = "local";
    public const string SettingsSection = "TenantEncryption:ProviderSettings";

    public static bool IsLocal(string name) => string.Equals(name, LocalName, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>TenantEncryption:ProviderSettings:*</c> flattened to colon-separated keys relative to the section.</summary>
    public static IReadOnlyDictionary<string, string?> SettingsOf(IConfiguration configuration)
    {
        var prefix = SettingsSection + ":";
        return configuration.GetSection(SettingsSection).AsEnumerable(makePathsRelative: false)
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kv.Value is not null)
            .ToDictionary(kv => kv.Key[prefix.Length..], kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    public static IKeyProvider Resolve(string name, IEnumerable<IKeyProviderFactory> factories, IReadOnlyDictionary<string, string?> settings)
    {
        var all = factories.ToList();
        var matches = all.Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            var known = all.Count == 0 ? "none registered" : string.Join(", ", all.Select(f => f.Name));
            throw new InvalidOperationException($"TenantEncryption:Provider is '{name}' but no IKeyProviderFactory with that name is registered (registered: {known}). Use 'local' for the file/env KEK.");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException($"TenantEncryption:Provider '{name}' matches {matches.Count} registered IKeyProviderFactory implementations; each name must be unique.");
        }

        return matches[0].Create(settings) ?? throw new InvalidOperationException($"The '{name}' key provider factory returned no provider.");
    }
}

/// <summary>
/// Startup proof for a custom provider: wrap and unwrap a random key and check the id round-trips. Not registered for the built-in local provider (nothing
/// remote to prove). A failure stops the host, because encrypted writes would fail later and less clearly.
/// </summary>
internal sealed class KeyProviderSelfTestService(IKeyProvider provider) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(provider.CurrentKekId))
        {
            throw new InvalidOperationException("The key provider reported an empty CurrentKekId.");
        }

        var dek = RandomNumberGenerator.GetBytes(32);
        var aad = "flowledger.keyprovider.selftest"u8.ToArray();
        var wrapped = provider.Wrap(dek, aad);
        if (!string.Equals(wrapped.KekId, provider.CurrentKekId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The key provider wrapped under KEK id '{wrapped.KekId}' but reports CurrentKekId '{provider.CurrentKekId}'.");
        }

        if (!provider.Unwrap(wrapped, aad).AsSpan().SequenceEqual(dek)) // a throwaway random key: no secret comparison
        {
            throw new InvalidOperationException("The key provider could not unwrap a key it just wrapped.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
