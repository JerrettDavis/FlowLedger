namespace FlowLedger.Web.ApiClient;

/// <summary>Generic integration-plugin routes (<c>/api/integrations/plugins</c>) and the plugin host-validation requests.</summary>
public sealed partial class FlowLedgerApiClient
{
    /// <summary>State is one of Disabled, NotConnected, Connected, NeedsAttention or HostPending.</summary>
    internal sealed record PluginStatusDto(string PluginId, bool Enabled, bool Connected, string? Company, string? Host, string State, string? Message,
        bool LocalNetworkAllowed = false);
    internal sealed record PluginTestDto(bool Ok, string? Company, string? Error);
    internal sealed record PluginProbeDto(bool Reachable, bool TlsValid, bool PublicAddressesOnly, bool Fingerprint, bool AllPassed, string? Detail);
    /// <summary>Status is one of Official, Approved, Pending, Rejected or Revoked.</summary>
    internal sealed record PluginHostDto(string PluginId, string Host, string Status, string? Reason, DateTimeOffset? DecidedAt, PluginProbeDto? Probe, DateTimeOffset? ProbedAt);

    internal sealed class PluginProblem(string message) : HttpRequestException(message);

    private static string PluginPath(string pluginId) => "/api/integrations/plugins/" + Uri.EscapeDataString(pluginId);

    internal async Task<PluginStatusDto?> PluginStatusAsync(string pluginId, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(PluginPath(pluginId) + "/status", ct);
        await CheckPluginAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<PluginStatusDto>(JsonOptions, ct);
    }

    internal async Task SetupPluginAsync(string pluginId, string baseUrl, string token, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(PluginPath(pluginId) + "/setup", new { baseUrl, token }, ct);
        await CheckPluginAsync(response, ct);
    }

    internal async Task<PluginTestDto> TestPluginAsync(string pluginId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(PluginPath(pluginId) + "/test", null, ct);
        await CheckPluginAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<PluginTestDto>(JsonOptions, ct) ?? throw new HttpRequestException();
    }

    internal async Task DisconnectPluginAsync(string pluginId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(PluginPath(pluginId) + "/disconnect", null, ct);
        await CheckPluginAsync(response, ct);
    }

    /// <summary>Submits a server for validation. Returns null when host approvals are unavailable (the API answers 404 "unavailable").</summary>
    internal async Task<PluginHostDto?> RequestPluginHostAsync(string pluginId, string url, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(PluginPath(pluginId) + "/hosts", new { url }, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await CheckPluginAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<PluginHostDto>(JsonOptions, ct);
    }

    /// <summary>This login's own server submissions; empty when host approvals are unavailable.</summary>
    internal async Task<PluginHostDto[]> MyPluginHostsAsync(string pluginId, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(PluginPath(pluginId) + "/hosts", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return [];
        }

        await CheckPluginAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<PluginHostDto[]>(JsonOptions, ct) ?? [];
    }

    /// <summary>A problem response (for example the 422 field error) becomes a <see cref="PluginProblem"/> carrying its detail text.</summary>
    private static async Task CheckPluginAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            foreach (var name in new[] { "detail", "title" })
            {
                if (problem.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } message)
                {
                    throw new PluginProblem(message);
                }
            }
        }

        response.EnsureSuccessStatusCode();
    }
}
