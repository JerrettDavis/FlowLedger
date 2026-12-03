using FlowLedger.Application.Features.Billing;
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
        services.AddSingleton<FlowLedger.Application.Features.Setup.ISetupBillingCheck>(sp => new SetupBillingCheck(sp.GetRequiredService<IOptions<BillingOptions>>(), configuration));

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
        return services;
    }

    private static EntitlementService NewEntitlements(IServiceProvider sp) =>
        new(sp.GetRequiredService<IOptions<BillingOptions>>().Value, sp.GetRequiredService<ILicenceProvider>(), sp.GetRequiredService<TimeProvider>());

    /// <summary>What startup would say if Billing:Mode were Enabled (the setup wizard asks before it saves Enabled), including the directory-store requirement.</summary>
    private sealed class SetupBillingCheck(IOptions<BillingOptions> options, IConfiguration configuration) : FlowLedger.Application.Features.Setup.ISetupBillingCheck
    {
        public IReadOnlyList<string> ProblemsIfEnabled()
        {
            var errors = BillingOptionsValidator.Validate(options.Value.WithModeEnabled());
            return configuration.GetValue<bool>(DirectoryFlag)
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
