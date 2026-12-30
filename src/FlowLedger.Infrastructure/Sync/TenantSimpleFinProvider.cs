using System.Net.Http.Headers;
using System.Text;
using FlowLedger.Domain.ValueObjects;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.Integrations.SimpleFin;
using FlowLedger.SharedKernel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Infrastructure.Sync;

/// <summary>One scoped Bridge client and response cache per distinct credential, including during worker fan-out.</summary>
internal sealed class TenantSimpleFinProvider(
    SimpleFinBridgeStore store, ITenantContext tenant, IHttpClientFactory clients,
    IOptions<SimpleFinOptions> options, ILogger<SimpleFinFinancialDataProvider> logger, TimeProvider clock)
    : IFinancialDataProvider
{
    internal const ConnectorTraits DeclaredTraits = ConnectorTraits.PerTenantAccess |
        ConnectorTraits.UserInitiatedLinking | ConnectorTraits.ReportsHoldingsSign;

    public string ProviderName => ConnectorIds.SimpleFin;
    public ConnectorTraits Traits => DeclaredTraits;
    public ProviderCapabilities Capabilities => ProviderCapabilities.Accounts |
        ProviderCapabilities.IncrementalTransactions | ProviderCapabilities.ConnectionHealth;

    private readonly Dictionary<string, (SimpleFinFinancialDataProvider Client, string Account, string Prefix)> _routes = new(StringComparer.Ordinal);
    private List<(SimpleFinFinancialDataProvider Client, string Prefix)>? _connections;
    private ConnectionHealth _health = ConnectionHealth.Healthy;

    internal async Task<bool> PrepareAsync(CancellationToken ct)
    {
        if (_connections is null)
        {
            var links = await store.ReadAsync(ct);
            _connections = links.Select(b => (Create(b.Url), b.NamespaceId == Guid.Empty ? "" : $"{b.NamespaceId:N}/")).ToList();
        }

        return _connections.Count != 0;
    }

    private SimpleFinFinancialDataProvider Create(string url)
    {
        var uri = new Uri(url);
        var http = clients.CreateClient(nameof(SimpleFinFinancialDataProvider));
        http.BaseAddress = new Uri(new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo))));
        var settings = options.Value;
        return new SimpleFinFinancialDataProvider(http, Options.Create(new SimpleFinOptions
        {
            AccessUrl = url, HistoryDays = settings.HistoryDays, OverlapDays = settings.OverlapDays,
            BackfillDays = settings.BackfillDays,
        }), logger, clock);
    }

    public async Task<ProviderMemberRef> BeginConnectionAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId.Value != tenant.TenantId || !await PrepareAsync(cancellationToken))
        {
            throw new NeedsUserActionProviderException("Connect your SimpleFIN Bridge first.");
        }

        return new ProviderMemberRef("simplefin", "SimpleFIN Bridge", ConnectionStatus.Connected);
    }

    public async Task<ConnectionStatus> GetConnectionStatusAsync(string memberProviderId, CancellationToken cancellationToken = default) =>
        await PrepareAsync(cancellationToken) ? ConnectionStatus.Healthy : ConnectionStatus.NeedsUserAction;

    public Task<ConnectionHealth> GetConnectionHealthAsync(string memberProviderId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_health);

    public async Task<IReadOnlyList<ProviderAccount>> GetAccountsAsync(string memberProviderId, CancellationToken cancellationToken = default)
    {
        await PrepareAsync(cancellationToken);
        var accounts = new List<ProviderAccount>();
        _routes.Clear();
        _health = ConnectionHealth.Healthy;
        ProviderException? failure = null;
        var succeeded = false;
        foreach (var (client, prefix) in _connections!)
        {
            try
            {
                var batch = await client.GetAccountsAsync(memberProviderId, cancellationToken);
                var health = await client.GetConnectionHealthAsync(memberProviderId, cancellationToken);
                if (health.Issue is not null)
                {
                    _health = health;
                }

                foreach (var account in batch)
                {
                    var id = prefix + account.ProviderId;
                    _routes[id] = (client, account.ProviderId, prefix);
                    accounts.Add(account with { ProviderId = id });
                }

                succeeded = true;
            }
            catch (ProviderException ex)
            {
                failure = ex;
                _health = ConnectionHealth.FromIssue(ProviderIssue.FromException(ex));
            }
        }

        if (!succeeded && failure is not null)
        {
            throw failure;
        }

        return accounts;
    }

    public async Task<TransactionPage> GetTransactionsAsync(string providerAccountId, SyncCursor cursor, int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        var (client, account, prefix) = _routes[providerAccountId];
        var page = await client.GetTransactionsAsync(account, cursor, pageSize, cancellationToken);
        return prefix.Length == 0 ? page : page with
        {
            Items = page.Items.Select(t => t with
            {
                ProviderAccountId = providerAccountId, ProviderId = t.ProviderId is null ? null : prefix + t.ProviderId,
            }).ToList(),
        };
    }

    public Task VerifyWebhookAsync(ReadOnlyMemory<byte> rawBody, string signatureHeader, CancellationToken cancellationToken = default) =>
        throw new InvalidWebhookSignatureException("SimpleFIN does not send webhooks.");

    public Task<ProviderWebhookEvent> ParseWebhookAsync(ReadOnlyMemory<byte> rawBody, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("SimpleFIN does not send webhooks.");
}
