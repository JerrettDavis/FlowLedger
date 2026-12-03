using FlowLedger.SharedKernel.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Encryption.Columns;

/// <summary>
/// ADR 0023 P4 switches. <c>TenantProtection:ColumnEncryption</c> (default false) turns encryption of the catalog columns on for new
/// writes. <c>TenantProtection:ColumnEncryptionAllowLegacyPlaintext</c> (default true while the flag is on) lets reads accept values
/// that are not envelopes, so mixed data works while the backfill runs; set it false once <c>--column-encryption-verify</c> reports
/// no plaintext left, and any plaintext that appears afterwards fails loudly. <c>TenantProtection:ColumnEncryptionWrite</c> (default true)
/// is the rollback switch: false keeps reads decrypting but makes new and edited rows store plaintext, so
/// <c>--column-encryption-decrypt-all</c> can converge to zero ciphertext (it requires legacy plaintext to stay tolerated).
/// <c>TenantProtection:TransactionTextEncryption</c> (default false, issue #296) adds the transaction text columns (description, merchant, notes,
/// suggested name, tags and the merge snapshot) to the encrypted set. It sits on top of <c>ColumnEncryption</c> and the blind fingerprint, and has the
/// same rollback story (write-off mode, decrypt-all, startup guard). <c>TenantProtection:OwnedTextEncryption</c> (default false, issue #310) adds the text of owned rows
/// that have no tenant column (transaction split notes, asset valuation notes); it sits on <c>ColumnEncryption</c> only and has the same rollback story.
/// </summary>
internal sealed record ColumnEncryptionSettings(bool Enabled, bool AllowLegacyPlaintext, bool WriteCiphertext = true, bool TransactionText = false, bool TransactionTextWrite = true, bool OwnedText = false, bool OwnedTextWrite = true)
{
    public const string FlagKey = "TenantProtection:ColumnEncryption";
    public const string LegacyKey = "TenantProtection:ColumnEncryptionAllowLegacyPlaintext";
    public const string WriteKey = "TenantProtection:ColumnEncryptionWrite";
    public const string TransactionTextKey = "TenantProtection:TransactionTextEncryption";
    public const string TransactionTextWriteKey = "TenantProtection:TransactionTextEncryptionWrite";
    public const string OwnedTextKey = "TenantProtection:OwnedTextEncryption";
    public const string OwnedTextWriteKey = "TenantProtection:OwnedTextEncryptionWrite";

    /// <summary>The catalog groups that are on: none while the column flag is off; the text group only with its own flag.</summary>
    public EncryptedColumnGroups Groups => !Enabled ? EncryptedColumnGroups.None
        : EncryptedColumnGroups.Core
            | (TransactionText ? EncryptedColumnGroups.TransactionText : EncryptedColumnGroups.None)
            | (OwnedText ? EncryptedColumnGroups.OwnedText : EncryptedColumnGroups.None);

    /// <summary>The groups new and edited rows are sealed for: all active groups, none in global rollback mode, and without the text group in the text-only rollback mode.</summary>
    public EncryptedColumnGroups SealGroups => !WriteCiphertext ? EncryptedColumnGroups.None
        : Groups & ~(TransactionTextWrite ? EncryptedColumnGroups.None : EncryptedColumnGroups.TransactionText) & ~(OwnedTextWrite ? EncryptedColumnGroups.None : EncryptedColumnGroups.OwnedText);

    public static ColumnEncryptionSettings From(IConfiguration configuration) =>
        new(configuration.GetValue(FlagKey, false), configuration.GetValue(LegacyKey, true), configuration.GetValue(WriteKey, true), configuration.GetValue(TransactionTextKey, false), configuration.GetValue(TransactionTextWriteKey, true), configuration.GetValue(OwnedTextKey, false), configuration.GetValue(OwnedTextWriteKey, true));
}

/// <summary>
/// What a store needs to know about transaction text encryption, read from the interceptors of the context it was given (so a context built without
/// them, in a test or a tool, behaves exactly like the flag being off, and one built with them can never run an SQL text query by mistake). While
/// <see cref="Enabled"/>, searching or sorting by text and grouping by merchant or tag run in memory per tenant after decrypt; <see cref="ScanLimit"/>
/// bounds how many rows one request decrypts (the per tenant quota, so it never truncates a real ledger).
/// </summary>
internal sealed record TransactionTextOptions(bool Enabled, IEnvelopeCipher? Cipher = null, bool WriteCiphertext = true, bool AllowLegacyPlaintext = true)
{
    public const int ScanLimit = FlowLedger.Application.Features.Transactions.TransactionQuota.MaxPerTenant;

    public static TransactionTextOptions Off { get; } = new(false);

    /// <summary>The options of <paramref name="db"/>: on when its options carry the column interceptors of a configuration with the transaction text group.</summary>
    public static TransactionTextOptions Of(DbContext db)
    {
        var interceptors = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (interceptors is null)
        {
            return Off;
        }

        var save = interceptors.OfType<ColumnEncryptionSaveInterceptor>().FirstOrDefault();
        var read = interceptors.OfType<ColumnDecryptionMaterializationInterceptor>().FirstOrDefault();
        return save is not null && read is not null && (save.Groups & EncryptedColumnGroups.TransactionText) != EncryptedColumnGroups.None
            ? new TransactionTextOptions(true, save.Cipher, save.Seals(EncryptedColumnGroups.TransactionText), read.AllowLegacyPlaintext)
            : Off;
    }

    /// <summary>
    /// Opens a stored value of a <c>transactions</c> text column the way the materializer does (legacy plaintext tolerated only while allowed, an envelope
    /// that does not authenticate always throws), for the lean projections that read <see cref="StoredText.Of"/> instead of loading the entity.
    /// </summary>
    public string? Open(string? stored, Guid tenantId, string column, Guid rowId)
    {
        if (stored is null || stored.Length == 0 || Cipher is null || (AllowLegacyPlaintext && !Cipher.IsEnvelope(stored)))
        {
            return stored;
        }

        return Cipher.Decrypt(stored, new EncryptionContext(tenantId, "transactions", column, rowId.ToString("D")));
    }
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
        var envelopeCipher = configuration.GetValue<bool>("TenantEncryption:Enabled");

        // The rollback command (decrypt-all) must work whatever the column flag says (it is the way out of a flag-off host that
        // refuses to start on ciphertext). It is a lazy singleton: registering it changes nothing until a command asks for it.
        if (!settings.Enabled && envelopeCipher)
        {
            services.AddSingleton(ColumnEncryptionBackfill.Create);
        }

        if (!settings.Enabled)
        {
            if (settings.TransactionText)
            {
                throw new InvalidOperationException($"{ColumnEncryptionSettings.TransactionTextKey} is true but {ColumnEncryptionSettings.FlagKey} is not: transaction text encryption sits on top of column encryption.");
            }

            if (settings.OwnedText)
            {
                throw new InvalidOperationException($"{ColumnEncryptionSettings.OwnedTextKey} is true but {ColumnEncryptionSettings.FlagKey} is not: owned row text encryption sits on top of column encryption.");
            }

            return services;
        }

        if (!envelopeCipher)
        {
            throw new InvalidOperationException($"{ColumnEncryptionSettings.FlagKey} is true but TenantEncryption:Enabled is not: column encryption needs the envelope cipher and a durable key store.");
        }

        if ((!settings.WriteCiphertext || !settings.TransactionTextWrite || !settings.OwnedTextWrite) && !settings.AllowLegacyPlaintext)
        {
            // Rollback mode writes plaintext; strict reads would throw on every row it writes (runbook step 1).
            throw new InvalidOperationException($"{ColumnEncryptionSettings.WriteKey}=false, {ColumnEncryptionSettings.TransactionTextWriteKey}=false or {ColumnEncryptionSettings.OwnedTextWriteKey}=false (rollback mode) needs {ColumnEncryptionSettings.LegacyKey}=true: plaintext written during the rollback must stay readable.");
        }

        if (settings.TransactionText && BlindFingerprintSettings.From(configuration).Mode != BlindFingerprintMode.WriteBlind)
        {
            // A clear fingerprint (account|date|amount|DESCRIPTION) under the unique index would carry every description this flag encrypts.
            throw new InvalidOperationException($"{ColumnEncryptionSettings.TransactionTextKey} is true but {BlindFingerprintSettings.FlagKey} is not: the blind fingerprint must be on (and --fingerprint-verify --require-complete clean) before transaction text is encrypted.");
        }

        services.AddSingleton(settings);
        services.AddSingleton(sp => new ColumnEncryptionInterceptors(sp.GetRequiredService<IEnvelopeCipher>(), settings.AllowLegacyPlaintext, settings.WriteCiphertext, settings.Groups, settings.SealGroups));
        services.AddSingleton(sp => new ColumnExportDecryptor(sp.GetRequiredService<IEnvelopeCipher>()));
        services.AddSingleton(ColumnEncryptionBackfill.Create);
        return services;
    }

    /// <summary>True when column encryption is on in configuration (the model-level interceptors are then added to the ledger context).</summary>
    public static bool IsEnabled(IConfiguration configuration) => ColumnEncryptionSettings.From(configuration).Enabled;

    /// <summary>Adds the save, materialization and query-guard interceptors to the context options.</summary>
    public static DbContextOptionsBuilder AddColumnEncryption(this DbContextOptionsBuilder options, IServiceProvider services) =>
        options.AddInterceptors(services.GetRequiredService<ColumnEncryptionInterceptors>().All);
}
