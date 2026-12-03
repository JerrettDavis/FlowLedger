using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// Feeds the values the operator saved in the setup wizard (#297) into the API host's configuration. Precedence, lowest to highest: appsettings.json,
/// appsettings.{env}.json, <b>wizard values</b>, then everything after those in the default stack (user secrets, environment variables, command line, the
/// <c>.local.json</c> override). So an environment variable always wins and the wizard shows that field as locked. Only registry fields marked
/// <see cref="SetupApply.Api"/> are applied; the rest are stored for verification and hand-off. Values are read once at startup (a change needs a restart);
/// a database that is down, not migrated yet or unreadable yields an empty source, never an exception. <c>Setup:IgnorePersisted=true</c> skips the
/// source entirely (the recovery switch if a saved value ever keeps the host from starting).
/// </summary>
public static class SetupConfigurationExtensions
{
    /// <summary>Inserts the persisted-wizard source after the appsettings files. Call once, right after the builder is created.</summary>
    public static IConfigurationBuilder AddPersistedSetup(this IConfigurationManager configuration, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var source = new SetupConfigurationSource(SetupLoadSettings.From(configuration));
        var index = -1;
        for (var i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is JsonConfigurationSource { Path: { } path }
                && (string.Equals(path, "appsettings.json", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, $"appsettings.{environmentName}.json", StringComparison.OrdinalIgnoreCase)))
            {
                index = i;
            }
        }

        configuration.Sources.Insert(index + 1, source);
        return configuration;
    }

    /// <summary>
    /// Re-reads the source once the host is built, when late configuration (test hosts, hosting-startup providers) may have supplied the connection
    /// string. Reloads only this provider.
    /// </summary>
    public static void RefreshPersistedSetup(this IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is IConfigurationRoot root && root.Providers.OfType<SetupConfigurationProvider>().FirstOrDefault() is { Loaded: false } provider)
        {
            provider.Refresh(SetupLoadSettings.From(configuration));
        }
    }
}

/// <summary>What the provider needs to read the table, captured from the configuration as it was at the time.</summary>
internal sealed record SetupLoadSettings(string? ConnectionString, SecretKeyRing Ring, bool Ignore, IReadOnlyList<string?> AddOnIds, IReadOnlyList<string?>? PackageIds = null)
{
    public static SetupLoadSettings From(IConfiguration configuration) => new(
        configuration.GetConnectionString("flowledger"),
        DependencyInjection.SecretsKeyRing(configuration, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey"),
        bool.TryParse(configuration["Setup:IgnorePersisted"], out var ignore) && ignore,
        [.. Enumerable.Range(0, 32).Select(i => configuration[$"Billing:AddOns:{i}:Id"]).TakeWhile(id => id is not null)],
        [.. Enumerable.Range(0, 32).Select(i => configuration[$"Billing:Packages:{i}:Id"]).TakeWhile(id => id is not null)]);
}

internal sealed class SetupConfigurationSource(SetupLoadSettings settings) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new SetupConfigurationProvider(settings);
}

internal sealed class SetupConfigurationProvider(SetupLoadSettings settings) : ConfigurationProvider
{
    private SetupLoadSettings _settings = settings;

    /// <summary>True once a read of the table succeeded (an empty table counts).</summary>
    public bool Loaded { get; private set; }

    /// <summary>The exception type name of the last failed read (never a message: it could name the server), or null.</summary>
    public string? LoadError { get; private set; }

    /// <summary>When the values were read; a value saved after this is not live until the next restart.</summary>
    public DateTimeOffset LoadedUtc { get; private set; } = DateTimeOffset.UtcNow;

    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Loaded = false;
        LoadError = null;
        LoadedUtc = DateTimeOffset.UtcNow;
        if (!_settings.Ignore && !string.IsNullOrWhiteSpace(_settings.ConnectionString))
        {
            try
            {
                var applied = SetupRegistry.Steps.SelectMany(s => s.Fields).Where(f => f.Apply == SetupApply.Api).Select(f => f.ConfigKey).ToHashSet(StringComparer.Ordinal);
                var cs = new NpgsqlConnectionStringBuilder(_settings.ConnectionString) { Timeout = 3, CommandTimeout = 5, Pooling = false }.ConnectionString;
                using var db = new HostDb(cs).Create();
                foreach (var row in db.SetupValues.AsNoTracking().Where(v => applied.Contains(v.ConfigKey)).ToList())
                {
                    var value = row.IsSecret ? SecretBox.Open(row.Value, _settings.Ring, EfSetupStore.Aad(row.ConfigKey)) : row.Value;
                    if (string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    if (row.ConfigKey == SetupRegistry.AddOnPricesKey)
                    {
                        foreach (var (key, price) in SetupAddOnPrices.Expand(_settings.AddOnIds, value, _settings.PackageIds))
                        {
                            data[key] = price;
                        }
                    }
                    else
                    {
                        data[row.ConfigKey] = value;
                    }
                }

                Loaded = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Table missing (not migrated yet), database down, bad connection string: start without wizard values.
                LoadError = ex.GetType().Name;
            }
        }

        Data = data;
    }

    internal void Refresh(SetupLoadSettings settings)
    {
        _settings = settings;
        Load();
        OnReload();
    }
}

/// <summary><see cref="ISetupHost"/> over the live configuration root.</summary>
internal sealed class SetupHost(IConfiguration configuration, IHostEnvironment environment) : ISetupHost
{
    private readonly DateTimeOffset _constructed = DateTimeOffset.UtcNow;

    public bool Enabled => !(bool.TryParse(configuration["Setup:Enabled"], out var enabled) && !enabled);

    public bool IsDevelopment => environment.IsDevelopment();

    public DateTimeOffset StartedUtc =>
        configuration is IConfigurationRoot root && root.Providers.OfType<SetupConfigurationProvider>().FirstOrDefault() is { } provider ? provider.LoadedUtc : _constructed;

    public string? ConfigValue(string configKey) => NullIfBlank(configuration[configKey]);

    public string? EnvironmentValue(string configKey)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return null;
        }

        var providers = root.Providers.ToList();
        var marker = providers.FindIndex(p => p is SetupConfigurationProvider);
        if (marker < 0)
        {
            marker = providers.FindLastIndex(p => p is JsonConfigurationProvider);
        }

        for (var i = marker + 1; i < providers.Count; i++)
        {
            if (providers[i].TryGet(configKey, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
