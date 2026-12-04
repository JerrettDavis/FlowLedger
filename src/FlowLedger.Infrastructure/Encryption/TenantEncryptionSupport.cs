using System.Collections.Concurrent;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Encryption;

/// <summary>Process-local <see cref="ITenantKeyStore"/> for tests and dev. Keys are lost on restart, so it is never registered by default;
/// P2 supplies the durable directory-store implementation.</summary>
internal sealed class InMemoryTenantKeyStore : ITenantKeyStore, ITenantKeyDestroyer
{
    public int DeleteKeys(Guid tenantId) => _records.Keys.Where(k => k.Item1 == tenantId).Count(k => _records.TryRemove(k, out _));

    private readonly ConcurrentDictionary<(Guid, int), TenantKeyRecord> _records = new();

    public IReadOnlyList<TenantKeyRecord> GetKeys(Guid tenantId) => [.. _records.Values.Where(r => r.TenantId == tenantId)];

    public void Save(TenantKeyRecord record) => _records[(record.TenantId, record.Version)] = record;
}

/// <summary>
/// The irreversible half of a key store (ADR 0023 P6 crypto-shred): permanently deletes every DEK version of a tenant. Kept apart from
/// <see cref="ITenantKeyStore"/> so only the operator command can reach it; nothing in the request path has a way to destroy keys.
/// </summary>
internal interface ITenantKeyDestroyer
{
    /// <summary>Deletes all wrapped DEK versions of the tenant and returns how many existed.</summary>
    int DeleteKeys(Guid tenantId);
}

/// <summary>Default auditor: drops events (used when nothing else is registered).</summary>
internal sealed class NullDekUnwrapAuditor : IDekUnwrapAuditor
{
    public void Unwrapped(DekUnwrapEvent unwrap)
    {
    }
}

/// <summary>Writes DEK unwraps to the host audit log as <c>dek.unwrap</c>. The hook is synchronous (EF converters are) and blocking on I/O is
/// banned here, so the append is queued on the thread pool: best effort, a failed or shutdown-lost append never blocks decryption.
/// The cache keeps this to one event per tenant/version per TTL window. Durable audit delivery is a later-phase follow-up.</summary>
internal sealed class AuditLogDekUnwrapAuditor(IAuditLog audit) : IDekUnwrapAuditor
{
    public void Unwrapped(DekUnwrapEvent unwrap)
    {
        var entry = new AuditEvent("dek.unwrap", "system", unwrap.TenantId, $"dek:v{unwrap.DekVersion};kek:{unwrap.KekId}", null, null, null, unwrap.OccurredUtc);
        _ = Task.Run(async () =>
        {
            try
            {
                await audit.AppendAsync(entry);
            }
            catch (Exception)
            {
                // best effort by design (see summary)
            }
        });
    }
}

/// <summary>
/// EF value-converter helpers (ADR 0023 P1). The converter is built once per property but the AAD needs the row, so the caller
/// supplies a <c>Func&lt;EncryptionContext&gt;</c> that resolves the context of the entity being read or written (P4 binds it to the
/// ambient tenant plus an entity-aware interceptor). Nothing in P1 attaches these to the model.
/// </summary>
internal static class EnvelopeValueConverters
{
    /// <param name="cipher">The envelope cipher.</param>
    /// <param name="context">Resolves the AAD context at conversion time.</param>
    /// <param name="allowLegacyPlaintext">While a backfill is in flight, values that are not envelopes are read as-is instead of failing. Off by default.</param>
    public static ValueConverter<string, string> ForString(IEnvelopeCipher cipher, Func<EncryptionContext> context, bool allowLegacyPlaintext = false) =>
        new(
            plain => cipher.Encrypt(plain, context()),
            stored => allowLegacyPlaintext && !cipher.IsEnvelope(stored) ? stored : cipher.Decrypt(stored, context()));
}

/// <summary>Settings for tenant envelope encryption (<c>TenantEncryption:*</c>), read once at registration. Off by default; nothing is registered while off.</summary>
internal sealed record TenantEncryptionSettings(bool Enabled, string? Kek, string? KekPrevious, string? KekFile, TimeSpan DekCacheTtl)
{
    public const string SectionName = "TenantEncryption";

    public static TenantEncryptionSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new TenantEncryptionSettings(
            section.GetValue<bool>("Enabled"),
            section["Kek"],
            section["KekPrevious"],
            section["KekFile"],
            section.GetValue<TimeSpan?>("DekCacheTtl") ?? TimeSpan.FromMinutes(5));
    }
}
internal static class TenantEncryptionRegistration
{
    /// <summary>ADR 0023 P1 wiring. Flag off (default): registers nothing, so existing behaviour is untouched. Flag on: needs a KEK and an
    /// <see cref="ITenantKeyStore"/> (registered by the host/P2; none is provided here on purpose, because an in-memory store would silently lose keys).</summary>
    public static IServiceCollection AddTenantEncryption(this IServiceCollection services, IConfiguration configuration)
    {
        var options = TenantEncryptionSettings.From(configuration);
        if (!options.Enabled)
        {
            return services;
        }

        var provider = LocalKeyProvider.From(options.Kek, options.KekPrevious, options.KekFile)
            ?? throw new InvalidOperationException("TenantEncryption:Enabled is true but no KEK is configured (TenantEncryption:Kek or :KekFile).");
        if (options.DekCacheTtl <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("TenantEncryption:DekCacheTtl must be positive.");
        }

        services.AddSingleton<IKeyProvider>(provider);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<IDekUnwrapAuditor>(
            services, sp => sp.GetService<IAuditLog>() is { } log ? new AuditLogDekUnwrapAuditor(log) : new NullDekUnwrapAuditor());
        services.AddSingleton(sp => new TenantKeyManager(
            sp.GetRequiredService<IKeyProvider>(), sp.GetRequiredService<ITenantKeyStore>(), sp.GetRequiredService<IDekUnwrapAuditor>(),
            sp.GetRequiredService<TimeProvider>(), options.DekCacheTtl));
        services.AddSingleton<ITenantKeyManager>(sp => sp.GetRequiredService<TenantKeyManager>());
        services.AddSingleton<IEnvelopeCipher>(sp => new EnvelopeCipher(sp.GetRequiredService<TenantKeyManager>()));
        services.AddSingleton<IBlindIndexer>(sp => new BlindIndexer(sp.GetRequiredService<TenantKeyManager>(), sp.GetService<IIndexSaltSource>()));
        return services;
    }
}
