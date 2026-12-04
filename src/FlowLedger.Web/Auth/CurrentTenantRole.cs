using Microsoft.AspNetCore.Components.Authorization;

namespace FlowLedger.Web.Auth;

/// <summary>
/// The signed-in login's role in its tenant (#353), for hiding what the API would refuse anyway (the API is the authority: this only spares people
/// failure messages). With <c>Tenancy:Roles:Enabled</c> off every login is an owner and nothing is hidden. The role is read once per circuit from the
/// linked-logins list (the row for the <c>fl_user</c> claim); an API that cannot answer leaves the UI unrestricted rather than hiding things wrongly.
/// </summary>
internal sealed class CurrentTenantRole(IConfiguration configuration, AuthenticationStateProvider auth, FlowLedger.Web.ApiClient.FlowLedgerApiClient api)
{
    public const string EnabledKey = "Tenancy:Roles:Enabled";

    public static readonly string[] Roles = ["viewer", "member", "admin", "owner"];

    private Task<string>? _role;

    /// <summary>True when this install enforces roles (the same switch the API reads; set it on both).</summary>
    public bool Enabled => bool.TryParse(configuration[EnabledKey], out var on) && on;

    /// <summary>"viewer", "member", "admin" or "owner".</summary>
    public Task<string> GetAsync() => _role ??= LoadAsync();

    public async Task<bool> AtLeastAsync(string required) => Rank(await GetAsync()) >= Rank(required);

    public static int Rank(string? role) => Array.IndexOf(Roles, role?.ToLowerInvariant());

    private async Task<string> LoadAsync()
    {
        if (!Enabled)
        {
            return "owner";
        }

        try
        {
            var user = (await auth.GetAuthenticationStateAsync()).User;
            if (Guid.TryParse(user.FindFirst(AuthSetup.UserClaim)?.Value, out var me)
                && (await api.GetLinkedLoginsAsync()).FirstOrDefault(l => l.UserId == me)?.Role is { Length: > 0 } role)
            {
                return role.ToLowerInvariant();
            }
        }
        catch (Exception ex) when (ex is FlowLedger.Web.ApiClient.ApiClientException or HttpRequestException)
        {
            // Not a definite answer: the API itself still decides every request.
        }

        return "owner";
    }
}
