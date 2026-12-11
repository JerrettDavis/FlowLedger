using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.Setup;

internal static class SetupRegistration
{
    /// <summary>Wires the setup wizard's store, host facts and probes. The probes are the only code that talks to Stripe, Cloudflare or an SMTP server, and only when the operator presses Verify.</summary>
    internal static void AddSetupWizard(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ISetupStore>(sp => new EfSetupStore(
            sp.GetRequiredService<HostDb>(),
            DependencyInjection.SecretsKeyRing(configuration, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey"),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new RolloutStatusRecorder(sp.GetRequiredService<ISetupStore>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddScoped<FlowLedger.Infrastructure.DataSafety.IBackupEvidence>(sp => new FlowLedger.Infrastructure.DataSafety.RunnerBackupEvidence(
            sp.GetRequiredService<FlowLedger.Infrastructure.DataSafety.BackupRunStore>(), sp.GetRequiredService<FlowLedger.Infrastructure.DataSafety.BackupRunner>()));
        // Pre-flight rehearsals hub (#338): the escrow proof needs the key lifecycle (present only with column encryption and the directory on); the duplicate-tenant
        // cleanup reads and erases through the host-wide unscoped context, the same path as backup-now and tenant offboarding.
        services.AddScoped<IEscrowRehearsal>(sp => new KeyLifecycleEscrowRehearsal(
            sp.GetService<FlowLedger.Infrastructure.Encryption.KeyLifecycle>(), sp.GetService<FlowLedger.SharedKernel.Encryption.IKeyProvider>(), configuration));
        services.AddScoped<IDuplicateTenantRehearsal>(sp => new DuplicateTenantRehearsal(sp.GetRequiredService<FlowLedger.Infrastructure.DataSafety.DuplicateTenantCleanup>()));
        services.AddSingleton<ISetupHost, SetupHost>();
        services.AddSingleton<IDatabaseProbe>(sp => new DatabaseRoleProbe(sp.GetRequiredService<HostDb>()));
        services.AddSingleton<ISmtpProbe, SmtpProbe>();
        services.AddSingleton<ISmtpTestSender, SmtpTestSender>();
        services.AddHttpClient<IDnsTxtResolver, DohTxtResolver>(client =>
        {
            client.BaseAddress = new Uri(configuration["Setup:Dns:DohUrl"] ?? "https://cloudflare-dns.com/dns-query");
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddHttpClient<IStripeReadClient, StripeReadClient>(client =>
        {
            client.BaseAddress = new Uri(configuration["Setup:Stripe:BaseUrl"] ?? "https://api.stripe.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddHttpClient<IStripeProvisioningClient, StripeProvisioningClient>(client =>
        {
            client.BaseAddress = new Uri(configuration["Setup:Stripe:BaseUrl"] ?? "https://api.stripe.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHttpClient<ISimpleFinProbe, SimpleFinProbe>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IMxProbe, MxProbe>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IOidcDiscoveryProbe, OidcDiscoveryProbe>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IQuilttProbe, QuilttProbe>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<ITurnstileProbe, TurnstileProbe>(client =>
        {
            client.BaseAddress = new Uri("https://challenges.cloudflare.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
    }
}
