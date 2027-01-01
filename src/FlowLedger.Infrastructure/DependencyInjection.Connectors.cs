using FlowLedger.Infrastructure.SimpleFin;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.Integrations.Mx;
using FlowLedger.Integrations.Quiltt;
using FlowLedger.Integrations.SimpleFin;
using FlowLedger.Integrations.Simulated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure;

// Connector registration group (#108): which connectors are on, the registry that serves them, and the local LLM query translator.
public static partial class DependencyInjection
{
    /// <summary>
    /// Provider selection is config-only (Mx:Enabled, SimpleFin:Enabled, Quiltt:Enabled, Connectors:Simulated). When MX is enabled,
    /// <see cref="MxCredentialsOptionsValidator"/> fails fast at startup if a required credential is missing: there is
    /// deliberately NO silent fallback to fake data when a real connector is enabled.
    /// </summary>
    private static void AddConnectors(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MxCredentialsOptions>()
            .BindConfiguration(MxCredentialsOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MxCredentialsOptions>, MxCredentialsOptionsValidator>();

        // Connectors are enabled per instance by configuration; accounts choose their connector (account_connector_links, ADR 0010).
        // Several real connectors may be on together. Simulated is on when no real connector is (or explicitly: Connectors:Simulated=true,
        // which adds fake demo accounts next to real ones - only for trying things out).
        var simpleFinEnabled = FlagOn(configuration, "SimpleFin:Enabled");
        var mxEnabled = FlagOn(configuration, $"{MxCredentialsOptions.SectionName}:Enabled");
        var quilttEnabled = FlagOn(configuration, "Quiltt:Enabled");
        var simulatedEnabled = (!simpleFinEnabled && !mxEnabled && !quilttEnabled) || FlagOn(configuration, "Connectors:Simulated");

        // The first enabled connector (SimpleFIN, MX, Quiltt, Simulated) is also the un-keyed "primary" IFinancialDataProvider for older call sites.
        var connectors = new List<ConnectorDescriptor>();
        services.AddScoped<SimpleFinBridgeStore>();
        services.AddHttpClient(QuickBooks.QuickBooksConnection.Purpose)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<Application.Features.Integrations.Plugins.IIntegrationPlugin, QuickBooks.QuickBooksPlugin>();
        services.AddSingleton<Application.Features.Integrations.Plugins.IPluginRegistry, Application.Features.Integrations.Plugins.PluginRegistry>();
        AddPluginHosts(services, configuration);
        AddInvoiceNinja(services);
        services.AddScoped<QuickBooks.QuickBooksConnection>();
        services.AddScoped<Application.Features.Integrations.IQuickBooksExchange, QuickBooks.QuickBooksExchange>();
        services.AddScoped<Application.Features.Integrations.IQuickBooksConnection>(sp => sp.GetRequiredService<QuickBooks.QuickBooksConnection>());
        services.AddMemoryCache();
        services.AddScoped<FlowLedger.Application.Features.Users.IBridgeSharing, BridgeSharing>();
        if (simpleFinEnabled)
        {
            services.AddSimpleFinProvider(configuration, registerAsDefault: connectors.Count == 0);
            var traits = SimpleFinFinancialDataProvider.DeclaredTraits;
            if (SecretsKeyRing(configuration, "Integrations:EncryptionKey", "HomeAssistant:EncryptionKey").CanSeal)
            {
                services.AddScoped<TenantSimpleFinProvider>();
                services.AddKeyedScoped<IFinancialDataProvider>(ConnectorIds.SimpleFin, (sp, _) => sp.GetRequiredService<TenantSimpleFinProvider>());
                services.AddScoped<IFinancialDataProvider>(sp => sp.GetRequiredService<TenantSimpleFinProvider>());
                traits = TenantSimpleFinProvider.DeclaredTraits;
            }

            connectors.Add(Describe(ConnectorIds.SimpleFin, "SimpleFIN Bridge", "Aggregator (personal)", traits));
        }

        if (mxEnabled)
        {
            services.AddMxProvider(configuration, registerAsDefault: connectors.Count == 0);
            connectors.Add(Describe(ConnectorIds.Mx, "MX", "Aggregator (widget)", MxFinancialDataProvider.DeclaredTraits));
        }

        if (quilttEnabled)
        {
            services.AddQuilttProvider(configuration, registerAsDefault: connectors.Count == 0);
            // Per-user profiles: Quiltt isolates each tenant itself, so unlike SimpleFIN/MX it is not tied to the household tenant.
            connectors.Add(Describe(ConnectorIds.Quiltt, "Quiltt", "Aggregator (embedded)", QuilttFinancialDataProvider.DeclaredTraits));
        }

        if (simulatedEnabled)
        {
            services.AddSimulatedProvider(configuration, registerAsDefault: connectors.Count == 0);
            connectors.Add(Describe(ConnectorIds.Simulated, "Simulated demo data", "Demo", SimulatedFinancialDataProvider.DeclaredTraits));
        }

        services.AddSingleton<FlowLedger.Application.Abstractions.IWebhookTelemetry, FlowLedger.Infrastructure.Observability.WebhookTelemetry>();
        services.AddScoped<FlowLedger.Application.Abstractions.IHouseholdTenantAccess, HouseholdTenantAccess>();
        services.AddScoped<FlowLedger.Application.Abstractions.IAccountConnectorLinkStore,
            FlowLedger.Infrastructure.Persistence.Repositories.EfAccountConnectorLinkStore>();
        services.AddScoped<FlowLedger.Application.Abstractions.IProviderAccountCatalog,
            FlowLedger.Infrastructure.Persistence.Repositories.EfProviderAccountCatalog>();
        services.AddScoped<IConnectorRegistry>(sp => new FlowLedger.Infrastructure.Sync.ConnectorRegistry(sp, connectors));
    }

    /// <summary>
    /// The plugin host allowlist around every plugin: the gate (fails closed without the directory store, which only exists when
    /// <c>TenantProtection:Directory</c> is on), the validation probe and its client, the checked plugin transport and the revocation
    /// writer. Each plugin that makes outbound calls adds its own clients with <see cref="AddPluginHttpClient"/>.
    /// </summary>
    internal static void AddPluginHosts(IServiceCollection services, IConfiguration configuration)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<Outbound.IHostAddressResolver>(services, Outbound.DnsHostAddressResolver.Instance);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);
        services.AddSingleton(_ => Application.Features.Integrations.Hosts.IntegrationHostOptions.From(k => configuration[k]));
        services.AddScoped(sp => new Application.Features.Integrations.Hosts.IntegrationHostGate(
            sp.GetService<Application.Features.Integrations.Hosts.IIntegrationHostStore>(),   // null unless the directory is on: the gate fails closed
            sp.GetRequiredService<Application.Features.Integrations.Hosts.IntegrationHostOptions>()));
        // No directory, no decision store, nothing to race with; AddTenantDirectory registers the advisory lock on the directory database.
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<Application.Features.Integrations.Hosts.IPluginHostLock>(
            services, Application.Features.Integrations.Hosts.NoPluginHostLock.Instance);
        services.AddHttpClient(Integrations.HostProbe.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(PluginPrimaryHandler)
            .WithoutRetries()
            .ConfigureHttpClient(c =>
            {
                c.Timeout = Integrations.PluginHttpClients.Timeout;
                c.MaxResponseContentBufferSize = Integrations.HostProbe.MaxResponseBytes;
            });
        services.AddSingleton<Application.Features.Integrations.Hosts.IHostProbe>(sp => new Integrations.HostProbe(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<Outbound.IHostAddressResolver>()));
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<Integrations.PluginHttpClientNames>(services);
        services.AddScoped<Integrations.PluginHttp>();
    }

    /// <summary>
    /// One pair of named clients per plugin (public, and household-local so a connection opened under the local-network exception is never pooled
    /// for anyone else): pinned-socket connect guard through the injectable resolver, no redirects, no cookies, 20 s, 256 KB buffered responses, and
    /// a final handler that refuses any request which did not come through <see cref="Integrations.PluginHttp"/> (and so through the host gate).
    /// The host's default resilience handler (<c>ConfigureHttpClientDefaults</c> in ServiceDefaults) is removed: a retry would re-send an
    /// already-checked request, token included, without passing the gate again, so one call is one gate check and one attempt.
    /// </summary>
    internal static IServiceCollection AddPluginHttpClient(IServiceCollection services, string pluginId)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<Outbound.IHostAddressResolver>(services, Outbound.DnsHostAddressResolver.Instance);
        services.AddSingleton(new Integrations.PluginHttpClientRegistration(pluginId));
        foreach (var local in new[] { false, true })
        {
            services.AddHttpClient(Integrations.PluginHttpClients.Name(pluginId, local))
                .ConfigurePrimaryHttpMessageHandler(PluginPrimaryHandler)
                .WithoutRetries()
                .AddHttpMessageHandler(() => new Integrations.GateCheckedHandler())
                .ConfigureHttpClient(c =>
                {
                    c.Timeout = Integrations.PluginHttpClients.Timeout;
                    c.MaxResponseContentBufferSize = Integrations.PluginHttpClients.MaxResponseBytes;
                });
        }

        return services;
    }

    /// <summary>
    /// The pinned-socket connect guard (<see cref="Outbound.HomeAssistantWebhookSender.CreateHandler(Outbound.IHostAddressResolver)"/>) with cookies off:
    /// plugin and probe handlers are pooled across tenants, so a cookie one tenant's server set must never be sent on another tenant's request.
    /// No proxy either (the environment's <c>HTTPS_PROXY</c> included): through a proxy the connect guard would check the proxy's address and
    /// the proxy would resolve the name, so a private destination could slip past the guard; the approved destination itself is always checked.
    /// </summary>
    private static HttpMessageHandler PluginPrimaryHandler(IServiceProvider sp)
    {
        var handler = Outbound.HomeAssistantWebhookSender.CreateHandler(sp.GetRequiredService<Outbound.IHostAddressResolver>());
        handler.UseCookies = false;
        handler.UseProxy = false;
        handler.Proxy = null;
        return handler;
    }

    /// <summary>
    /// Drops the resilience handlers the host adds to every client (<c>ConfigureHttpClientDefaults</c> in ServiceDefaults), so a plugin or probe call
    /// is sent once: each attempt has to come through the host gate, and a pipeline retry would not. The stable counterpart of the experimental
    /// <c>RemoveAllResilienceHandlers</c>.
    /// </summary>
    private static IHttpClientBuilder WithoutRetries(this IHttpClientBuilder builder) =>
        builder.ConfigureAdditionalHttpMessageHandlers((handlers, _) =>
        {
            for (var i = handlers.Count - 1; i >= 0; i--)
            {
                if (handlers[i] is Microsoft.Extensions.Http.Resilience.ResilienceHandler)
                {
                    handlers.RemoveAt(i);
                }
            }
        });

    /// <summary>
    /// Invoice Ninja: <c>InvoiceNinja</c> options (bound, validated at start; off by default), the descriptor, its guarded clients (host gate
    /// marker, pinned socket, plus the shared connector call guard: ledger and the <c>InvoiceNinja:CallsPaused</c> kill switch) and the scoped
    /// connection, keyed by the descriptor id as the plugin registry expects.
    /// </summary>
    internal static void AddInvoiceNinja(IServiceCollection services)
    {
        const string id = InvoiceNinja.InvoiceNinjaPlugin.Id;
        services.AddOptions<InvoiceNinja.InvoiceNinjaOptions>()
            .BindConfiguration(InvoiceNinja.InvoiceNinjaOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<Application.Features.Integrations.Plugins.IIntegrationPlugin, InvoiceNinja.InvoiceNinjaPlugin>();
        AddPluginHttpClient(services, id);
        foreach (var local in new[] { false, true })
        {
            services.AddHttpClient(Integrations.PluginHttpClients.Name(id, local))
                .AddConnectorCallGuard(id, "InvoiceNinja:CallsPaused",
                    sp => new ConnectorCallPolicy(sp.GetRequiredService<IOptionsMonitor<InvoiceNinja.InvoiceNinjaOptions>>().CurrentValue.CallsPaused, 0, 0));
        }

        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<
            Application.Features.Integrations.Plugins.IPluginActor, Integrations.NoHouseholdOwnerPluginActor>(services);
        services.AddScoped<InvoiceNinja.InvoiceNinjaClient>();
        services.AddKeyedScoped<Application.Features.Integrations.Plugins.IPluginConnection, InvoiceNinja.InvoiceNinjaConnection>(id);
    }

    private static bool FlagOn(IConfiguration configuration, string key) => bool.TryParse(configuration[key], out var on) && on;

    private static ConnectorDescriptor Describe(string id, string displayName, string kind, ConnectorTraits traits) =>
        new(id, displayName, kind, !traits.HasFlag(ConnectorTraits.PerTenantAccess), traits);

    /// <summary>Local LLM (Ollama) for "ask a question" -> query. Loopback by default; data never leaves the machine.</summary>
    private static void AddQueryTranslator(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FlowLedger.Infrastructure.Ai.OllamaOptions>()
            .BindConfiguration(FlowLedger.Infrastructure.Ai.OllamaOptions.SectionName)
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.TimeoutSeconds > 0,
                "Ai:Ollama:BaseUrl must be an absolute URL and TimeoutSeconds positive.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FlowLedger.Infrastructure.Ai.OllamaOptions>>().Value);
        services.AddHttpClient<FlowLedger.Application.Features.Query.IQueryTranslator, FlowLedger.Infrastructure.Ai.OllamaQueryTranslator>(
            (sp, c) =>
            {
                var o = sp.GetRequiredService<FlowLedger.Infrastructure.Ai.OllamaOptions>();
                c.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");
                c.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
            });
    }
}
