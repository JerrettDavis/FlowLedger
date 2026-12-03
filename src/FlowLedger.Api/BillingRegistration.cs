using FlowLedger.Application.Features.Billing;
using Microsoft.Extensions.Options;

namespace FlowLedger.Api;

internal static class BillingRegistration
{
    /// <summary>
    /// Binds <c>Billing</c> (default Disabled: every feature on, existing installs unchanged) and refuses to boot on an inconsistent Enabled configuration.
    /// B1 registers no licence store; <see cref="NoLicenceProvider"/> is replaced when the directory store lands.
    /// </summary>
    internal static IServiceCollection AddFlowLedgerBilling(this IServiceCollection services)
    {
        services.AddOptions<BillingOptions>()
            .BindConfiguration(BillingOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<BillingOptions>, BillingOptionsValidation>();

        services.AddSingleton<ILicenceProvider, NoLicenceProvider>();
        services.AddSingleton<IEntitlementService>(sp =>
            new EntitlementService(sp.GetRequiredService<IOptions<BillingOptions>>().Value, sp.GetRequiredService<ILicenceProvider>(), sp.GetRequiredService<TimeProvider>()));
        return services;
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
