using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// ADR 0023 P4 switches. <c>TenantProtection:ColumnEncryption</c> (default false) turns encryption of the catalog columns on for new
/// writes. <c>TenantProtection:ColumnEncryptionAllowLegacyPlaintext</c> (default true while the flag is on) lets reads accept values
/// that are not envelopes, so mixed data works while the backfill runs; set it false once <c>--column-encryption-verify</c> reports
/// no plaintext left, and any plaintext that appears afterwards fails loudly.
/// </summary>
internal sealed record ColumnEncryptionSettings(bool Enabled, bool AllowLegacyPlaintext)
{
    public const string FlagKey = "TenantProtection:ColumnEncryption";
    public const string LegacyKey = "TenantProtection:ColumnEncryptionAllowLegacyPlaintext";

    public static ColumnEncryptionSettings From(IConfiguration configuration) =>
        new(configuration.GetValue(FlagKey, false), configuration.GetValue(LegacyKey, true));
}

internal static class ColumnEncryptionRegistration
{
    /// <summary>
    /// Flag off (default): registers nothing. Flag on: needs the P1 envelope cipher (<c>TenantEncryption:Enabled</c>, a KEK, and the P2
    /// directory as the durable key store), otherwise the host refuses to start rather than silently run unencrypted.
    /// </summary>
    public static IServiceCollection AddColumnEncryption(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = ColumnEncryptionSettings.From(configuration);
        if (!settings.Enabled)
        {
            return services;
        }

        if (!configuration.GetValue<bool>("TenantEncryption:Enabled"))
        {
            throw new InvalidOperationException($"{ColumnEncryptionSettings.FlagKey} is true but TenantEncryption:Enabled is not: column encryption needs the envelope cipher and a durable key store.");
        }

        services.AddSingleton(settings);
        services.AddSingleton(sp => new ColumnEncryptionInterceptors(sp.GetRequiredService<IEnvelopeCipher>(), settings.AllowLegacyPlaintext));
        services.AddSingleton(sp => new ColumnEncryptionBackfill(
            sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetRequiredService<IEnvelopeCipher>(), sp.GetService<FlowLedger.Infrastructure.HostStores.IAuditLog>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>True when column encryption is on in configuration (the model-level interceptors are then added to the ledger context).</summary>
    public static bool IsEnabled(IConfiguration configuration) => ColumnEncryptionSettings.From(configuration).Enabled;

    /// <summary>Adds the save, materialization and query-guard interceptors to the context options.</summary>
    public static DbContextOptionsBuilder AddColumnEncryption(this DbContextOptionsBuilder options, IServiceProvider services) =>
        options.AddInterceptors(services.GetRequiredService<ColumnEncryptionInterceptors>().All);
}
