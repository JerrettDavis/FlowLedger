namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{

    // ── Linked logins (several IdP accounts → one tenant) ───────────────────────────────────────────
    public sealed record LinkedLoginDto(Guid UserId, string Issuer, string Subject, string? Email, string? DisplayName, DateTimeOffset LastLoginUtc);
    public sealed record LinkCodeDto(string Code, DateTimeOffset ExpiresUtc);

    public async Task<IReadOnlyList<LinkedLoginDto>> GetLinkedLoginsAsync(CancellationToken ct = default) =>
        await GetJsonAsync<List<LinkedLoginDto>>("/api/users/identities", "load linked logins", ct: ct) ?? [];

    public async Task<LinkCodeDto?> CreateLinkCodeAsync(CancellationToken ct = default) =>
        await ExecuteAsync("create link code", async () =>
        {
            var response = await _http.PostAsync("/api/users/link-code", null, ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<LinkCodeDto>(JsonOptions, ct) : null;
        });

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
