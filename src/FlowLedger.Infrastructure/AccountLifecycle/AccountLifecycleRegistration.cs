using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.Billing;
using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FlowLedger.Infrastructure.AccountLifecycle;

internal static class AccountLifecycleRegistration
{
    /// <summary>
    /// #316 user-facing account deletion. Off by default (<c>AccountLifecycle:SelfDelete:Enabled=false</c>): only the options and inert stand-ins are registered and nothing
    /// else changes. On: needs <c>TenantProtection:Directory=true</c> (the pending state lives on the directory tenant row) and throws at startup otherwise.
    /// </summary>
    public static AccountLifecycleOptions Read(IConfiguration configuration)
    {
        var days = int.TryParse(configuration[AccountLifecycleOptions.GraceDaysKey], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var d)
            ? d
            : AccountLifecycleOptions.DefaultGraceDays;
        return new AccountLifecycleOptions(configuration.GetValue(AccountLifecycleOptions.EnabledKey, false), Math.Clamp(days, 1, 365));
    }

    public static IServiceCollection AddAccountLifecycle(this IServiceCollection services, IConfiguration configuration)
    {
        var options = Read(configuration);
        services.AddSingleton(options);
        if (!options.Enabled)
        {
            // The Application handlers are registered by convention, so their ports must exist; these never lock, schedule or purge anything.
            services.AddSingleton<IAccountDeletionStore, DisabledAccountDeletionStore>();
            services.TryAddSingleton<ITenantBillingCancellation, NoBillingCancellation>();
            services.AddScoped<IAccountPurger, DisabledAccountPurger>();
            return services;
        }

        if (!configuration.GetValue<bool>(TenantDirectorySettings.FlagKey))
        {
            throw new InvalidOperationException($"{AccountLifecycleOptions.EnabledKey} is true but {TenantDirectorySettings.FlagKey} is false: the pending-deletion state lives in the tenant directory.");
        }

        services.TryAddSingleton<DirectoryTenantRefResolver>();
        services.AddSingleton<IAccountDeletionStore, DirectoryAccountDeletionStore>();
        services.TryAddSingleton<ITenantBillingCancellation, NoBillingCancellation>();
        services.AddScoped<IAccountPurger>(sp => new AccountPurger(
            sp.GetRequiredService<ITenantErasure>(),
            sp.GetService<FlowLedger.Infrastructure.Encryption.KeyLifecycle>(),
            sp.GetService<FlowLedger.Infrastructure.HostStores.IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
