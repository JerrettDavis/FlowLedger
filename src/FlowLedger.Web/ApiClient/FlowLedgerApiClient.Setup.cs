namespace FlowLedger.Web.ApiClient;

public sealed partial class FlowLedgerApiClient
{
    // ── Operator setup wizard (#297): household owner only; the API answers 403 to anyone else ──

    /// <summary>The wizard overview, or null when it is not available (switched off, or the caller is not the operator).</summary>
    public async Task<SetupOverviewDto?> GetSetupAsync(CancellationToken ct = default)
    {
        return await ExecuteAsync("read the setup wizard", async () =>
        {
            var response = await _http.GetAsync("/api/setup", ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SetupOverviewDto>(JsonOptions, ct) : null;
        });
    }

    /// <summary>The onboarding hub (#338): every step and rehearsal in dependency order with status, blockers and the next action; null when the wizard is not available.</summary>
    public async Task<SetupHubDto?> GetSetupHubAsync(CancellationToken ct = default)
    {
        return await ExecuteAsync("read the onboarding hub", async () =>
        {
            var response = await _http.GetAsync("/api/setup/hub", ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SetupHubDto>(JsonOptions, ct) : null;
        });
    }

    /// <summary>Saves field values for a step. A null value keeps what is stored, an empty string clears it. Secrets are sent once and never read back.</summary>
    public Task<SetupStepDto> SaveSetupStepAsync(string stepId, IReadOnlyDictionary<string, string?> values, CancellationToken ct = default) =>
        SetupCallAsync<SetupStepDto>("save the setup step", HttpMethod.Put, $"/api/setup/steps/{Uri.EscapeDataString(stepId)}", new { values }, ct);

    public Task<SetupVerifyOutcomeDto> VerifySetupStepAsync(string stepId, CancellationToken ct = default) =>
        SetupCallAsync<SetupVerifyOutcomeDto>("verify the setup step", HttpMethod.Post, $"/api/setup/steps/{Uri.EscapeDataString(stepId)}/verify", null, ct);

    /// <summary>Runs a provider step's read-only live check (SimpleFIN, MX, Quiltt, Turnstile, social sign-in) and returns its per-line results.</summary>
    public Task<SetupVerifyOutcomeDto> LiveCheckSetupStepAsync(string stepId, CancellationToken ct = default) =>
        SetupCallAsync<SetupVerifyOutcomeDto>("run the live check", HttpMethod.Post, $"/api/setup/steps/{Uri.EscapeDataString(stepId)}/live-check", null, ct);

    public Task<SetupStepDto> ConfirmSetupLiveAsync(bool confirmed, string? phrase, CancellationToken ct = default) =>
        SetupCallAsync<SetupStepDto>("confirm live mode", HttpMethod.Post, "/api/setup/stripe/live-confirmation", new { confirmed, phrase }, ct);

    /// <summary>Creates the Stripe products, prices, webhook and portal configuration from the billing catalogue. A dry run (the default) only reads.</summary>
    public Task<SetupProvisionOutcomeDto> ProvisionSetupStripeAsync(bool dryRun, bool replaceWebhook, CancellationToken ct = default) =>
        SetupCallAsync<SetupProvisionOutcomeDto>("provision Stripe", HttpMethod.Post, "/api/setup/stripe/provision", new { dryRun, replaceWebhook }, ct);

    /// <summary>Sends one real test message through the saved SMTP settings to <paramref name="to"/>.</summary>
    public Task<SetupTestEmailOutcomeDto> SendSetupTestEmailAsync(string to, CancellationToken ct = default) =>
        SetupCallAsync<SetupTestEmailOutcomeDto>("send the test email", HttpMethod.Post, "/api/setup/smtp/test-send", new { to }, ct);

    /// <summary>Checks the From domain's SPF, DKIM and DMARC records and returns the records to add.</summary>
    public Task<SetupDnsReportDto> CheckSetupEmailDnsAsync(string? dkimSelector, CancellationToken ct = default) =>
        SetupCallAsync<SetupDnsReportDto>("check the email DNS records", HttpMethod.Post, "/api/setup/smtp/dns-check", new { dkimSelector }, ct);

    /// <summary>Generates a key. The value in the result is the only time it is ever shown.</summary>
    public Task<SetupGeneratedKeyDto> GenerateSetupKeyAsync(string purpose, CancellationToken ct = default) =>
        SetupCallAsync<SetupGeneratedKeyDto>("generate the key", HttpMethod.Post, $"/api/setup/keys/{Uri.EscapeDataString(purpose)}/generate", null, ct);

    public Task<SetupStepDto> ConfirmSetupKeyBackupAsync(string purpose, string keyId, string? readBack = null, CancellationToken ct = default) =>
        SetupCallAsync<SetupStepDto>("confirm the key backup", HttpMethod.Post, $"/api/setup/keys/{Uri.EscapeDataString(purpose)}/confirm-backup", new { keyId, readBack }, ct);

    public Task<SetupModeOutcomeDto> SetSetupModeAsync(string? signupMode, string? billingMode, CancellationToken ct = default) =>
        SetupCallAsync<SetupModeOutcomeDto>("save the modes", HttpMethod.Put, "/api/setup/mode", new { signupMode, billingMode }, ct);

    // -- Pre-flight rehearsals hub (#338). Stripe and email run through the calls above. --

    public Task<RehearsalOverviewDto> GetSetupRehearsalsAsync(CancellationToken ct = default) =>
        SetupCallAsync<RehearsalOverviewDto>("read the rehearsals", HttpMethod.Get, "/api/setup/rehearsals", null, ct);

    /// <summary>Proves the pasted escrow copies. The values are checked on the server and discarded; the client keeps nothing.</summary>
    public Task<EscrowRehearsalOutcomeDto> ProveSetupEscrowAsync(string kek, string? directoryKey, CancellationToken ct = default) =>
        SetupCallAsync<EscrowRehearsalOutcomeDto>("check the escrow copy", HttpMethod.Post, "/api/setup/rehearsals/escrow/prove", new { kek, directoryKey }, ct);

    public Task<DuplicateDetectionDto> DetectSetupDuplicatesAsync(CancellationToken ct = default) =>
        SetupCallAsync<DuplicateDetectionDto>("check for duplicate tenants", HttpMethod.Post, "/api/setup/rehearsals/duplicates/detect", null, ct);

    public Task<DuplicateSnapshotOutcomeDto> SnapshotSetupDuplicatesAsync(CancellationToken ct = default) =>
        SetupCallAsync<DuplicateSnapshotOutcomeDto>("take the snapshot", HttpMethod.Post, "/api/setup/rehearsals/duplicates/snapshot", null, ct);

    public Task<DuplicateRemovalOutcomeDto> RemoveSetupDuplicateAsync(Guid tenantId, string confirmation, CancellationToken ct = default) =>
        SetupCallAsync<DuplicateRemovalOutcomeDto>("remove the duplicate tenant", HttpMethod.Post, "/api/setup/rehearsals/duplicates/remove", new { tenantId, confirmation }, ct);

    /// <summary>One setup call: a failure throws with the server's own explanation (never the request, which may hold a secret).</summary>
    private async Task<T> SetupCallAsync<T>(string operation, HttpMethod method, string url, object? body, CancellationToken ct)
        where T : class
    {
        return await ExecuteAsync(operation, async () =>
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: JsonOptions);
            }

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ApiClientException(
                    await ReadProblemDetailAsync(response, ct) ?? $"Couldn't {operation} (server returned {(int)response.StatusCode}).",
                    response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
                   ?? throw new ApiClientException($"Couldn't {operation} (the server returned nothing).", response.StatusCode);
        });
    }
}
