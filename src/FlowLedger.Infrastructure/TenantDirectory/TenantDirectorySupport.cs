using System.Security.Cryptography;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace FlowLedger.Infrastructure.TenantDirectory;

/// <summary>
/// Settings for the tenant directory (ADR 0023 P2). Off by default: <c>TenantProtection:Directory=false</c> registers nothing, so
/// existing installs behave exactly as before. On: needs <c>ConnectionStrings:directory</c> (a store distinct from the ledger's) and a
/// directory HMAC key (<c>TenantProtection:DirectoryKey</c> base64 32 bytes, or <c>TenantProtection:DirectoryKeyFile</c>).
/// </summary>
internal sealed record TenantDirectorySettings(bool Enabled, string? DirectoryConnection, string? LedgerConnection, string? DirectoryKey, string? DirectoryKeyFile)
{
    public const string FlagKey = "TenantProtection:Directory";
    public const string ConnectionName = "directory";

    public static TenantDirectorySettings From(IConfiguration configuration) => new(
        configuration.GetValue<bool>(FlagKey),
        configuration.GetConnectionString(ConnectionName),
        configuration.GetConnectionString("flowledger"),
        configuration["TenantProtection:DirectoryKey"],
        configuration["TenantProtection:DirectoryKeyFile"]);

    /// <summary>The startup guard. Throws when the directory is enabled but misconfigured; a no-op while disabled.</summary>
    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(DirectoryConnection))
        {
            throw new InvalidOperationException($"{FlagKey} is true but ConnectionStrings:{ConnectionName} is not set. The directory needs its own store.");
        }

        if (SameStore(DirectoryConnection, LedgerConnection))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{ConnectionName} points at the same store as ConnectionStrings:flowledger (same host, port, database and user). " +
                "The directory must be a separate store so a ledger leak cannot be joined to identities.");
        }

        if (ResolveKey() is null)
        {
            throw new InvalidOperationException($"{FlagKey} is true but no directory key is configured (TenantProtection:DirectoryKey or :DirectoryKeyFile).");
        }
    }

    /// <summary>The 32-byte directory key, or null when none is configured.</summary>
    public byte[]? ResolveKey()
    {
        var key = SecretBox.ParseKey(DirectoryKey);
        if (key is null && !string.IsNullOrWhiteSpace(DirectoryKeyFile) && File.Exists(DirectoryKeyFile))
        {
            key = File.ReadAllLines(DirectoryKeyFile).Select(SecretBox.TryParseKey).OfType<byte[]>().FirstOrDefault();
        }

        return key;
    }

    /// <summary>True when two connection strings address the same host, port, database and user (or are textually equal).</summary>
    public static bool SameStore(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        if (string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        var x = new NpgsqlConnectionStringBuilder(a);
        var y = new NpgsqlConnectionStringBuilder(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase)
            && x.Port == y.Port
            && string.Equals(x.Database, y.Database, StringComparison.Ordinal)
            && string.Equals(x.Username, y.Username, StringComparison.Ordinal);
    }
}

/// <summary>
/// Derives the pseudonymous id ledger rows carry: <c>ledger_tenant_id = HMAC-SHA256(directory_key, tenant_ref)</c>, truncated to 128 bits.
/// Deterministic (the same ref always maps to the same id) and one way: without the key, a ledger id cannot be linked to a
/// <c>tenant_ref</c>, login, email or subject, and the directory key is never stored next to the ledger.
/// </summary>
internal interface ILedgerTenantIdDeriver
{
    Guid Derive(Guid tenantRef);
}

internal sealed class HmacLedgerTenantIdDeriver : ILedgerTenantIdDeriver
{
    private readonly byte[] _key;

    public HmacLedgerTenantIdDeriver(byte[] directoryKey)
    {
        if (directoryKey is not { Length: >= 32 })
        {
            throw new ArgumentException("The directory key must be at least 32 bytes.", nameof(directoryKey));
        }

        _key = directoryKey;
    }

    public Guid Derive(Guid tenantRef)
    {
        Span<byte> message = stackalloc byte[16];
        tenantRef.TryWriteBytes(message, bigEndian: true, out _);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_key, message, mac);
        return new Guid(mac[..16], bigEndian: true);
    }
}

/// <summary>
/// Durable <see cref="ITenantKeyStore"/> in the directory schema (satisfies the P1 requirement). Wrapped DEKs only; the KEK lives in
/// the key provider. <see cref="Save"/> inserts a new version, or replaces an existing one only when the KEK id changes (a rewrap).
/// A second writer racing to create the same version (same KEK) loses with an exception rather than overwriting the winner's key,
/// which would orphan data already encrypted under it.
/// </summary>
internal sealed class DirectoryTenantKeyStore(DirectoryDb directory) : ITenantKeyStore, FlowLedger.Infrastructure.Encryption.ITenantKeyDestroyer
{
    /// <summary>Crypto-shred: deletes every wrapped DEK of the tenant. The blind-index root is the tenant's oldest DEK, so it goes with them.</summary>
    public int DeleteKeys(Guid tenantId)
    {
        using var db = directory.Create();
        return db.Database.ExecuteSql($"DELETE FROM directory.tenant_keys WHERE ledger_tenant_id = {tenantId}");
    }

    public IReadOnlyList<TenantKeyRecord> GetKeys(Guid tenantId)
    {
        using var db = directory.Create();
        return [.. db.TenantKeys.AsNoTracking().Where(k => k.LedgerTenantId == tenantId).AsEnumerable()
            .Select(k => new TenantKeyRecord(k.LedgerTenantId, k.Version, new WrappedKey(k.KekId, k.WrappedBlob), k.CreatedUtc))];
    }

    public void Save(TenantKeyRecord record)
    {
        using var db = directory.Create();
        var rows = db.Database.ExecuteSql($"""
            INSERT INTO directory.tenant_keys (ledger_tenant_id, version, kek_id, wrapped_blob, created_utc)
            VALUES ({record.TenantId}, {record.Version}, {record.Wrapped.KekId}, {record.Wrapped.Blob}, {record.CreatedUtc})
            ON CONFLICT (ledger_tenant_id, version) DO UPDATE
              SET kek_id = EXCLUDED.kek_id, wrapped_blob = EXCLUDED.wrapped_blob
              WHERE directory.tenant_keys.kek_id <> EXCLUDED.kek_id
            """);
        if (rows == 0)
        {
            throw new InvalidOperationException($"Data key version {record.Version} already exists for this tenant under the same KEK; refusing to overwrite it.");
        }
    }
}

/// <summary>Applies the directory schema migrations (and nothing on the ledger). A no-op when the directory is not enabled.</summary>
internal sealed class DirectoryMigrationHostedService(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<DirectoryDb>() is { } directory)
        {
            await using var db = directory.Create();
            await db.Database.MigrateAsync(cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class TenantDirectoryRegistration
{
    /// <summary>ADR 0023 P2 wiring. Flag off (default): registers nothing. Flag on: validates (separate store, key present; throws at
    /// startup otherwise) and registers the directory store, the id deriver and the durable key store.</summary>
    public static IServiceCollection AddTenantDirectory(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = TenantDirectorySettings.From(configuration);
        if (!settings.Enabled)
        {
            return services;
        }

        settings.Validate();
        var directory = new DirectoryDb(settings.DirectoryConnection!);
        services.AddSingleton(settings);
        services.AddSingleton(directory);
        services.AddSingleton<ILedgerTenantIdDeriver>(new HmacLedgerTenantIdDeriver(settings.ResolveKey()!));
        services.AddSingleton(sp => new LedgerIdentityCache(directory, sp.GetRequiredService<ILedgerTenantIdDeriver>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<FlowLedger.Infrastructure.Encryption.IIndexSaltSource>(sp => sp.GetRequiredService<LedgerIdentityCache>());   // issue #315: blind fingerprint salt follows a re-keyed tenant
        services.AddSingleton<ITenantKeyStore, DirectoryTenantKeyStore>();
        services.AddSingleton<FlowLedger.Infrastructure.HostStores.IRetiredLedgerIds>(sp => new DirectoryRetiredLedgerIds(directory, sp.GetRequiredService<ILedgerTenantIdDeriver>()));
        services.AddScoped(sp => new DirectoryPopulator(sp.GetRequiredService<FlowLedger.Infrastructure.Persistence.HostDb>(), directory, sp.GetRequiredService<TimeProvider>()));
        services.AddScoped(sp => new TenantRekeyer(
            sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.LedgerShards>(), sp.GetRequiredService<FlowLedger.Infrastructure.Sharding.ITenantShardResolver>(), directory,
            sp.GetRequiredService<ILedgerTenantIdDeriver>(), sp.GetRequiredService<LedgerIdentityCache>(), sp.GetService<FlowLedger.Infrastructure.Encryption.TenantKeyManager>(),
            sp.GetService<FlowLedger.SharedKernel.Encryption.IEnvelopeCipher>(), DependencyInjection.SecretsKeyRing(configuration, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey"),
            sp.GetRequiredService<FlowLedger.Application.Features.Users.ITenantErasure>(), sp.GetService<FlowLedger.Infrastructure.HostStores.IAuditLog>(), sp.GetRequiredService<TimeProvider>(),
            TimeSpan.FromSeconds(Math.Max(configuration.GetValue("TenantProtection:ShardCacheSeconds", 30), (int)LedgerIdentityCache.Ttl.TotalSeconds) + 2),
            sp.GetService<FlowLedger.Application.Features.Integrations.Plugins.IPluginRegistry>()));
        // Hosted-mode plugin host allowlist: global decisions here, the tenant's own requests in the ledger.
        services.AddScoped<FlowLedger.Application.Features.Integrations.Hosts.IIntegrationHostStore>(sp => new DirectoryIntegrationHostStore(
            directory, sp.GetRequiredService<FlowLedger.Infrastructure.Persistence.FlowLedgerDbContext>(), sp.GetRequiredService<FlowLedger.SharedKernel.ITenantContext>(),
            sp.GetRequiredService<FlowLedger.Application.Features.Integrations.Plugins.IPluginRegistry>(), sp.GetRequiredService<TimeProvider>()));
        // Decisions and connection saves for one (plugin, host) take turns on an advisory lock in the directory database, which every process shares.
        services.AddSingleton<FlowLedger.Application.Features.Integrations.Hosts.IPluginHostLock>(new FlowLedger.Infrastructure.Integrations.PostgresPluginHostLock(directory.ConnectionString));
        FlowLedger.Infrastructure.Billing.BillingInfrastructureRegistration.AddBillingInfrastructure(services, configuration);   // ADR 0024 B2; no-op unless Billing:Mode is Enabled
        return services;
    }

    /// <summary>Applies directory migrations at host start (used by <c>--migrate</c> and the opt-in auto-migrate path). No-op when disabled.</summary>
    public static IServiceCollection AddDirectoryMigrationService(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DirectoryMigrationHostedService>());
        return services;
    }
}
