using FlowLedger.Application.Features.Billing;
using FlowLedger.Infrastructure.TenantDirectory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure.Billing;

internal static class BillingInfrastructureRegistration
{
    /// <summary>
    /// ADR 0024 B2. Registers the directory-backed billing store and the Stripe adapter, and only when <c>Billing:Mode</c> is Enabled (called
    /// from the tenant directory wiring, so it also needs the directory on). Disabled (the default) registers nothing: no store, no Stripe
    /// client, no outbound call. The host validates the Billing section itself and refuses to start on an incomplete one.
    /// </summary>
    internal static IServiceCollection AddBillingInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() is not { Mode: BillingMode.Enabled } billing)
        {
            return services;
        }

        services.AddSingleton(sp => new BillingCatalogue(sp.GetRequiredService<IOptions<BillingOptions>>().Value));
        services.AddSingleton<DirectoryTenantRefResolver>();
        services.AddSingleton<DirectoryBillingStore>();
        services.AddSingleton<IBillingStore>(sp => sp.GetRequiredService<DirectoryBillingStore>());
        services.AddSingleton<ILicenceStore>(sp => sp.GetRequiredService<DirectoryBillingStore>());
        services.AddSingleton<IBillingProvider>(sp =>
            new StripeBillingProvider(sp.GetRequiredService<IOptions<BillingOptions>>().Value, sp.GetRequiredService<BillingCatalogue>(), sp.GetRequiredService<TimeProvider>()));
        // #316: the cancel hook account deletion calls. The same Stripe adapter instance serves both interfaces.
        services.AddSingleton<ISubscriptionCanceller>(sp => (ISubscriptionCanceller)sp.GetRequiredService<IBillingProvider>());
        services.AddSingleton<FlowLedger.Application.Features.Users.ITenantBillingCancellation>(sp =>
            new TenantBillingCancellation(sp.GetRequiredService<DirectoryBillingStore>(), sp.GetRequiredService<ISubscriptionCanceller>()));
        // ADR 0024 B3: connectivity metering and the operator margin report, over the same directory store.
        services.AddSingleton<DirectoryUsageStore>();
        services.AddSingleton<IUsageMeter>(sp => sp.GetRequiredService<DirectoryUsageStore>());
        services.AddSingleton<IMarginDataSource>(sp => sp.GetRequiredService<DirectoryUsageStore>());
        services.AddSingleton(sp => new ConnectivityMarginService(billing, sp.GetRequiredService<IMarginDataSource>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}
