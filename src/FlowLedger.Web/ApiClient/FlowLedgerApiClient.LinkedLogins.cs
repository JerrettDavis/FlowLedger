namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{

    // ── Linked logins (several IdP accounts → one tenant) ───────────────────────────────────────────
    /// <summary><see cref="Role"/> is viewer, member, admin or owner (#353).</summary>
    public sealed record LinkedLoginDto(Guid UserId, string Issuer, string Subject, string? Email, string? DisplayName, DateTimeOffset LastLoginUtc, string Role = "owner");
    public sealed record LinkCodeDto(string Code, DateTimeOffset ExpiresUtc, string Role = "member");

    public async Task<IReadOnlyList<LinkedLoginDto>> GetLinkedLoginsAsync(CancellationToken ct = default) =>
        await GetJsonAsync<List<LinkedLoginDto>>("/api/users/identities", "load linked logins", ct: ct) ?? [];

    /// <summary>Issues a link code; the login that redeems it gets <paramref name="role"/> (null = the server default, member).</summary>
    public async Task<LinkCodeDto?> CreateLinkCodeAsync(string? role = null, CancellationToken ct = default) =>
        await ExecuteAsync("create link code", async () =>
        {
            var url = role is null ? "/api/users/link-code" : $"/api/users/link-code?role={Uri.EscapeDataString(role)}";
            var response = await _http.PostAsync(url, null, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<LinkCodeDto>(JsonOptions, ct) : null;
        });

    /// <summary>Sets a login's role (owner only). False when the server refused (last owner, unknown login, roles off).</summary>
    public async Task<bool> SetLoginRoleAsync(Guid userId, string role, CancellationToken ct = default) =>
        await ExecuteAsync("change login role", async () =>
            (await _http.PutAsync($"/api/users/identities/{userId}/role/{Uri.EscapeDataString(role)}", null, ct)).IsSuccessStatusCode);

    /// <summary>Makes <paramref name="userId"/> an owner and demotes the caller to admin (owner only).</summary>
    public async Task<bool> MakeOwnerAsync(Guid userId, CancellationToken ct = default) =>
        await ExecuteAsync("transfer ownership", async () =>
            (await _http.PostAsync($"/api/users/identities/{userId}/make-owner", null, ct)).IsSuccessStatusCode);

    /// <summary>Links the signed-in login to the tenant that issued <paramref name="code"/>. True on success.</summary>
    public async Task<bool> RedeemLinkCodeAsync(Guid userId, string code, CancellationToken ct = default) =>
        await ExecuteAsync("redeem link code", async () =>
        {
            var response = await _http.PostAsJsonAsync("/api/users/link", new { userId, code }, JsonOptions, ct);
            return response.IsSuccessStatusCode;
        });

    public async Task<bool> UnlinkLoginAsync(Guid userId, CancellationToken ct = default) =>
        await ExecuteAsync("unlink login", async () =>
            (await _http.DeleteAsync($"/api/users/identities/{userId}", ct)).IsSuccessStatusCode);

    /// <summary><see cref="Scheduled"/> is true when the server runs the soft-delete lifecycle (#316): nothing is erased until <see cref="PurgeAfterUtc"/>.</summary>
    public sealed record DeleteMyDataResult(int TotalRows, int FilesDeleted, bool Scheduled = false, DateTimeOffset? PurgeAfterUtc = null);

    /// <summary>
    /// Owner self-service erasure (#189): permanently deletes the signed-in tenant's data. <paramref name="confirmation"/> must be the typed
    /// phrase "DELETE MY DATA". Returns null when the server refused (wrong phrase, or the household tenant).
    /// </summary>
    public async Task<DeleteMyDataResult?> DeleteMyDataAsync(string confirmation, CancellationToken ct = default) =>
        await ExecuteAsync("delete my data", async () =>
        {
            var response = await _http.PostAsJsonAsync("/api/account/delete-my-data", new { confirmation }, JsonOptions, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<DeleteMyDataResult>(JsonOptions, ct) : null;
        });

    /// <summary>Restores an account inside its deletion grace period (#316). False when there was nothing to restore.</summary>
    public async Task<bool> CancelAccountDeletionAsync(CancellationToken ct = default) =>
        await ExecuteAsync("restore account", async () => (await _http.PostAsync("/api/account/deletion/cancel", null, ct)).IsSuccessStatusCode);

    public async Task<TransactionDto?> CreateTransactionAsync(CreateTransactionRequest request, CancellationToken ct = default)
    {
        return await ExecuteAsync("create transaction", async () =>
        {
            var response = await _http.PostAsJsonAsync("/api/transactions", request, JsonOptions, ct);
            if (!response.IsSuccessStatusCode)
            {
                LogNonSuccessCreatingTransaction((int)response.StatusCode);
                throw new ApiClientException(
                    $"Couldn't create transaction (server returned {(int)response.StatusCode}).",
                    response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<TransactionDto>(JsonOptions, ct);
        });
    }
}
