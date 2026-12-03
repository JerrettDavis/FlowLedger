using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.Setup;
using FlowLedger.SharedKernel;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api;

internal static class BillingRegistration
{
    /// <summary>The ADR 0023 flag that turns the directory store on (billing tables live there).</summary>
    private const string DirectoryFlag = "TenantProtection:Directory";

    /// <summary>
    /// Binds <c>Billing</c> (default Disabled: every feature on, existing installs unchanged). While Disabled nothing else is registered:
    /// no store, no Stripe client, no endpoints, no calls out. Enabled needs a complete configuration (Stripe key, signing secret, Price ids,
    /// redirect URLs) and the tenant directory (<c>TenantProtection:Directory</c>), because billing tables live there and never in the ledger;
    /// the host refuses to start otherwise.
    /// </summary>
    internal static IServiceCollection AddFlowLedgerBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BillingOptions>()
            .BindConfiguration(BillingOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<BillingOptions>, BillingOptionsValidation>();
        services.AddSingleton<ISetupBillingCheck>(sp => new SetupBillingCheck(configuration));

        if (configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() is not { Mode: not BillingMode.Disabled } options)
        {
            services.AddSingleton<ILicenceProvider, NoLicenceProvider>();
            services.AddSingleton<IEntitlementService>(sp => NewEntitlements(sp));
            return services;
        }

        var errors = BillingOptionsValidator.Validate(options);
        if (!configuration.GetValue<bool>(DirectoryFlag))
        {
            errors = [.. errors, $"{DirectoryFlag} must be true when Billing:Mode is Enabled: billing tables live in the tenant directory store."];
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Billing:Mode is Enabled but the configuration is not usable: " + string.Join(" ", errors));
        }

        services.AddHttpContextAccessor();
        services.AddSingleton<ILicenceProvider>(sp =>
        {
            var accessor = sp.GetRequiredService<IHttpContextAccessor>();
            return new StoredLicenceProvider(sp.GetRequiredService<ILicenceStore>(), () => accessor.HttpContext?.RequestServices.GetService<ITenantContext>()?.TenantId);
        });
        services.AddSingleton<IEntitlementService>(sp => NewEntitlements(sp));
        services.AddSingleton(sp => new SubscriptionStatusService(
            sp.GetRequiredService<IOptions<BillingOptions>>().Value,
            sp.GetRequiredService<ILicenceProvider>(),
            sp.GetRequiredService<IEntitlementService>(),
            sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    private static EntitlementService NewEntitlements(IServiceProvider sp) =>
        new(sp.GetRequiredService<IOptions<BillingOptions>>().Value, sp.GetRequiredService<ILicenceProvider>(), sp.GetRequiredService<TimeProvider>());

    /// <summary>What startup would say if Billing:Mode were Enabled (the setup wizard asks before it saves Enabled), including the directory-store requirement.</summary>
    private sealed class SetupBillingCheck(IConfiguration configuration) : ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending)
        {
            // The options bound at startup do not include what the operator saved since: judge the configuration the API will have after a restart.
            var ids = Enumerable.Range(0, 32).Select(i => configuration[$"Billing:AddOns:{i}:Id"]).TakeWhile(id => id is not null).ToList();
            var packageIds = Enumerable.Range(0, 32).Select(i => configuration[$"Billing:Packages:{i}:Id"]).TakeWhile(id => id is not null).ToList();
            var overlay = pending.Where(kv => kv.Key != SetupRegistry.AddOnPricesKey).ToList();
            overlay.AddRange(SetupAddOnPrices.Expand(ids, pending.GetValueOrDefault(SetupRegistry.AddOnPricesKey), packageIds));
            var effective = new ConfigurationBuilder().AddConfiguration(configuration).AddInMemoryCollection(overlay).Build();
            if (effective.GetSection(BillingOptions.SectionName).Get<BillingOptions>() is not { } bound)
            {
                return ["The Billing configuration section is missing."];
            }

            var errors = BillingOptionsValidator.Validate(bound.WithModeEnabled());
            return effective.GetValue<bool>(DirectoryFlag)
                ? errors
                : [.. errors, $"{DirectoryFlag} must be true when Billing:Mode is Enabled: billing tables live in the tenant directory store."];
        }
    }

    private sealed class BillingOptionsValidation : IValidateOptions<BillingOptions>
    {
        public ValidateOptionsResult Validate(string? name, BillingOptions options)
        {
            var errors = BillingOptionsValidator.Validate(options);
            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
