using FlowLedger.Application.Features.HomeAssistant;
using FlowLedger.Application.Features.Integrations.Plugins;

namespace FlowLedger.Application.Features.Integrations.Hosts;

/// <param name="Normalized">The origin the connection must use (<c>scheme://host[:port]</c>), or null when the address was refused outright.</param>
internal sealed record HostGateResult(bool Allowed, HostStatus? Status, string? Normalized, string? Reason)
{
    /// <summary>Allowed only under the household owner's local-network exception: the request must use the household-only connection pool.</summary>
    public bool LocalNetwork { get; init; }
}

/// <param name="SaasMode"><c>SAAS_MODE</c>: the allowlist is always enforced and <c>IntegrationHosts:Mode=Open</c> is ignored.</param>
/// <param name="OpenMode"><c>IntegrationHosts:Mode=Open</c> as configured (self-hosted only; see <see cref="Open"/>).</param>
/// <param name="AutoApprove"><c>IntegrationHosts:AutoApprove</c>: approve a requested host when every automated check passed. Off by default.</param>
internal sealed record IntegrationHostOptions(bool SaasMode, bool OpenMode, bool AutoApprove)
{
    /// <summary>Open mode in effect: never on a SAAS_MODE installation.</summary>
    public bool Open => OpenMode && !SaasMode;

    public static IntegrationHostOptions From(Func<string, string?> read) => new(
        On(read("SAAS_MODE")),
        string.Equals(read("IntegrationHosts:Mode")?.Trim(), "Open", StringComparison.OrdinalIgnoreCase),
        On(read("IntegrationHosts:AutoApprove")));

    private static bool On(string? value) => (bool.TryParse(value, out var on) && on) || value?.Trim() == "1";
}

/// <summary>
/// The one allowlist decision for a plugin URL, made when a connection is saved and again before every request. Order:
/// <list type="number">
/// <item>A plugin that does not require the allowlist is allowed under the ordinary <see cref="IntegrationUrl"/> rules.</item>
/// <item>Self-hosted only: the household owner may reach a local-network address (the existing exception; its own connection pool).</item>
/// <item>The URL is normalised with <see cref="IntegrationHost.TryNormalize(string?, bool, out string?, out string?)"/>; a refusal is final and
/// no lookup is made. The normalised origin is what the caller must connect to, so the allowlist and the socket see one identity.</item>
/// <item>A descriptor's official host is allowed without any store.</item>
/// <item>Self-hosted <c>IntegrationHosts:Mode=Open</c> allows any host that normalised (ignored under SAAS_MODE).</item>
/// <item>Without the directory store (<c>TenantProtection:Directory</c> off) everything else fails closed.</item>
/// <item>Otherwise only an operator-approved host is allowed.</item>
/// </list>
/// The pinned-socket transport still checks every resolved address at connect time, so an allowed name that later resolves privately is refused there.
/// </summary>
internal sealed class IntegrationHostGate(IIntegrationHostStore? store, IntegrationHostOptions options)
{
    public const string UnavailableReason = "host approvals are unavailable on this installation";

    public async Task<HostGateResult> CheckAsync(PluginDescriptor plugin, string baseUrl, bool isHouseholdOwner, CancellationToken ct)
    {
        if (!plugin.RequiresHostAllowlist)
        {
            return UrlRules(baseUrl, isHouseholdOwner);
        }

        if (isHouseholdOwner && !options.SaasMode && UrlRules(baseUrl, allowLocal: true) is { Allowed: true, LocalNetwork: true } local)
        {
            return local;
        }

        if (!IntegrationHost.TryNormalize(baseUrl, allowNonDefaultPorts: options.Open, out var normalized, out var error))
        {
            return new HostGateResult(false, null, null, error);
        }

        if (IsOfficial(plugin, normalized!))
        {
            return new HostGateResult(true, HostStatus.Official, normalized, null);
        }

        if (options.Open)
        {
            return new HostGateResult(true, null, normalized, null);
        }

        if (store is null)
        {
            return new HostGateResult(false, null, normalized, UnavailableReason);
        }

        var decision = await store.FindAsync(plugin.Id, normalized!, ct);
        return decision?.Status switch
        {
            HostStatus.Approved or HostStatus.Official => new HostGateResult(true, decision.Status, normalized, null),
            null => new HostGateResult(false, null, normalized, "This host isn't approved yet. Submit it for validation."),
            HostStatus.Pending => new HostGateResult(false, HostStatus.Pending, normalized, "This host is waiting for an operator to approve it."),
            var status => new HostGateResult(false, status, normalized,
                $"This host was {status.ToString()!.ToLowerInvariant()} by the operator{(decision.Reason is { Length: > 0 } r ? ": " + r : ".")}"),
        };
    }

    private static bool IsOfficial(PluginDescriptor plugin, string normalized) =>
        plugin.OfficialHosts.Any(o => IntegrationHost.TryNormalize(o, allowNonDefaultPorts: true, out var official, out _)
            && string.Equals(official, normalized, StringComparison.Ordinal));

    /// <summary>The base integration URL rules (SSRF), with the origin rebuilt from the parsed host's IDNA form.</summary>
    private static HostGateResult UrlRules(string baseUrl, bool allowLocal)
    {
        if (!IntegrationUrl.TryValidate(baseUrl, allowLocal, out var url, out var error) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return new HostGateResult(false, null, null, error ?? "Enter a valid address.");
        }

        string origin;
        try
        {
            var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
            origin = uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port}";
        }
        catch (UriFormatException)
        {
            return new HostGateResult(false, null, null, "The server name is not a valid domain name.");
        }

        var local = HomeAssistantWebhookUrl.ClassifyHost(uri.DnsSafeHost) == HomeAssistantWebhookUrl.NetworkKind.Local;
        return new HostGateResult(true, null, origin, null) { LocalNetwork = local };
    }
}
