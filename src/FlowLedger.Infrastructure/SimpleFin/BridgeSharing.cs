using FlowLedger.Application.Features.Users;
using FlowLedger.Infrastructure.HostStores;
using FlowLedger.Integrations.Abstractions;
using FlowLedger.SharedKernel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace FlowLedger.Infrastructure.SimpleFin;

// Claim a one-use token exactly once. Only a short-lived opaque reference and account labels
// go to the browser. A preview cannot be synced by the worker or reused by another login.
internal sealed class BridgeSharing(
    SimpleFinBridgeStore store, ITenantContext tenant, IUserDirectory users,
    IMemoryCache cache, TimeProvider clock, IServiceProvider services) : IBridgeSharing
{
    private sealed class Preview(string sealedUrl, string[] ids, bool existing)
    {
        public string SealedUrl => sealedUrl;
        public string[] Accounts => ids;
        public bool Existing => existing;
        public int Claimed;
    }

    private (Guid Tenant, Guid Login, Guid Preview) Key(Guid login, Guid id) => (tenant.TenantId, login, id);

    public async Task<BridgePreview?> PreviewAsync(Guid? acting, string credential, CancellationToken ct)
    {
        var login = acting ?? tenant.TenantId;
        if (!store.Enabled || !await store.CanConnectAsync(acting, ct))
        {
            return null;
        }

        var existing = string.IsNullOrWhiteSpace(credential);
        var url = existing ? await store.PersonalUrlAsync(login, ct) : await SimpleFinCredentials.ResolveAsync(credential, ct);
        if (url is null)
        {
            return null;
        }

        try
        {
            var provider = services.GetRequiredService<TenantSimpleFinProvider>();
            var accounts = await provider.PreviewAsync(url, ct);
            var id = Guid.NewGuid();
            cache.Set(Key(login, id), new Preview(store.ProtectPreview(url, id), [.. accounts.Select(a => a.ProviderId)], existing), TimeSpan.FromMinutes(15));
            return new BridgePreview(id, [.. accounts.Select(a => new BridgeAccount(a.ProviderId, a.Name))]);
        }
        catch (ProviderException)
        {
            return null;
        }
    }

    public async Task<LinkOutcome> ApplyAsync(Guid? acting, BridgeSelection choice, Guid? joining, string? code, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var login = acting ?? tenant.TenantId;
        if (!store.Enabled || (joining.HasValue && joining != acting)
            || choice.From > today || choice.From < today.AddYears(-1) || choice.Accounts is not { Length: > 0 }
            || !cache.TryGetValue<Preview>(Key(login, choice.PreviewId), out var preview) || preview is null
            || preview.Existing != joining.HasValue || choice.Accounts.Any(id => !preview.Accounts.Contains(id, StringComparer.Ordinal))
            || !await store.CanConnectAsync(acting, ct)
            || store.OpenPreview(preview.SealedUrl, choice.PreviewId) is not { } url
            || Interlocked.Exchange(ref preview.Claimed, 1) != 0)
        {
            return LinkOutcome.InvalidOrExpired;
        }

        try
        {
            var outcome = LinkOutcome.InvalidOrExpired;
            if (joining.HasValue && users is EfUserDirectory directory)
            {
                outcome = await directory.RedeemAsync(login, code ?? string.Empty, tenant.TenantId,
                    (target, token) => store.ShareAsync(target, login, url, choice.Accounts, choice.From, services, token), ct);
            }
            else if (!joining.HasValue && await store.SaveSelectionAsync(login, url, choice.Accounts, choice.From, ct))
            {
                outcome = LinkOutcome.Linked;
            }

            if (outcome == LinkOutcome.Linked)
            {
                cache.Remove(Key(login, choice.PreviewId));
                return outcome;
            }

            Interlocked.Exchange(ref preview.Claimed, 0);
            return outcome;
        }
        catch
        {
            Interlocked.Exchange(ref preview.Claimed, 0);
            throw;
        }
    }
}
