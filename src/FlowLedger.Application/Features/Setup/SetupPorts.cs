namespace FlowLedger.Application.Features.Setup;

/// <summary>One change to persist. A null <see cref="Value"/> deletes the row.</summary>
internal sealed record SetupValueWrite(string ConfigKey, string? Value, bool IsSecret);

/// <summary>Port: host-wide persistence of wizard state (Infrastructure: <c>setup_steps</c> and <c>setup_values</c>, secrets sealed).</summary>
internal interface ISetupStore
{
    /// <summary>False when no encryption key is configured: secrets are then refused rather than stored in the clear.</summary>
    bool CanStoreSecrets { get; }

    Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct);

    /// <summary>Every persisted value, secrets opened. Only <see cref="SetupService"/> may call this; nothing it returns is sent to a client.</summary>
    Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct);

    /// <summary>Upserts the writes and moves the step back to InProgress (a changed value is unverified again).</summary>
    Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct);

    Task SetStateAsync(SetupStepState state, CancellationToken ct);
}

/// <summary>Port: facts about the running host that the wizard reports (Infrastructure reads <c>IConfiguration</c>).</summary>
internal interface ISetupHost
{
    bool FossMode => bool.TryParse(ConfigValue("FOSS_MODE"), out var enabled) && enabled;

    /// <summary>
    /// The value from a configuration source that outranks persisted wizard values (environment variables, command line, user secrets, the local override
    /// file), or null. A non-null answer means the field is "locked by environment": the wizard cannot change what the host will use.
    /// </summary>
    string? EnvironmentValue(string configKey);

    /// <summary>The effective value from any source, including values the wizard persisted and the provider loaded at startup.</summary>
    string? ConfigValue(string configKey);

    /// <summary>When this process started; a value saved after it is not live until the next restart.</summary>
    DateTimeOffset StartedUtc { get; }

    /// <summary>False when <c>Setup:Enabled=false</c> switched the wizard off (the endpoints then answer 404).</summary>
    bool Enabled { get; }

    /// <summary>True in Development, where http origins and test-mode shortcuts are accepted.</summary>
    bool IsDevelopment { get; }
}

/// <summary>A read-only check of one step. Fake in tests; the real ones live behind the probes below.</summary>
internal interface ISetupVerifier
{
    string Id { get; }

    Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct);
}

/// <summary>A probe failed for a reason the operator can act on. The message must never contain a secret.</summary>
internal sealed class SetupProbeException : Exception
{
    public SetupProbeException(string message)
        : base(message)
    {
    }

    public SetupProbeException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public SetupProbeException()
    {
    }
}

internal sealed record StripePriceInfo(string Id, bool Active, bool LiveMode, bool Recurring);

/// <summary>Port: read-only Stripe calls (retrieve the account, retrieve a price). Never creates, updates or deletes anything.</summary>
internal interface IStripeReadClient
{
    /// <summary>Retrieves the account the key belongs to. Returns its id. Throws <see cref="SetupProbeException"/> with an actionable message on failure.</summary>
    Task<string> GetAccountIdAsync(string secretKey, CancellationToken ct);

    /// <summary>Retrieves a price, or null when Stripe says it does not exist for this key (wrong mode or wrong account).</summary>
    Task<StripePriceInfo?> GetPriceAsync(string secretKey, string priceId, CancellationToken ct);
}

internal sealed record SmtpProbeRequest(string Host, int Port, bool StartTls, string? UserName, string? Password);

/// <summary>Port: connect to the SMTP server, negotiate TLS and authenticate. Sends no mail.</summary>
internal interface ISmtpProbe
{
    Task ProbeAsync(SmtpProbeRequest request, CancellationToken ct);
}

/// <summary>Port: asks Cloudflare whether a Turnstile secret is a real one, using a dummy token (siteverify answers differently for a bad secret and a bad token).</summary>
internal interface ITurnstileProbe
{
    /// <summary>True when Cloudflare recognised the secret; false when it rejected it. Throws <see cref="SetupProbeException"/> when Cloudflare cannot be reached.</summary>
    Task<bool> SecretAcceptedAsync(string secret, CancellationToken ct);
}

/// <summary>Port: one read-only SimpleFIN Bridge call (<c>GET {access-url}/accounts?balances-only=1</c>). The access URL carries the credentials; it must never reach a log, an exception message or a response.</summary>
internal interface ISimpleFinProbe
{
    /// <summary>Throws <see cref="SetupProbeException"/> with an actionable message when the Bridge rejects the access URL or cannot be reached.</summary>
    Task ProbeAsync(string accessUrl, CancellationToken ct);
}

/// <summary>Port: one read-only MX call (list users, one record). Basic auth with the client id and API key; nothing is created.</summary>
internal interface IMxProbe
{
    /// <param name="environment">"sandbox" or "production"; picks the MX host.</param>
    Task ProbeAsync(string environment, string clientId, string apiKey, CancellationToken ct);
}

/// <summary>The fields of an OpenID Connect discovery document the live check reads.</summary>
internal sealed record OidcMetadata(string Issuer, string? AuthorizationEndpoint, string? TokenEndpoint);

/// <summary>Port: fetch a provider's public OIDC discovery document (one anonymous GET; no credential, no user login). The URL is chosen by the verifier, never by the operator.</summary>
internal interface IOidcDiscoveryProbe
{
    /// <summary>Throws <see cref="SetupProbeException"/> when the document cannot be fetched or is not valid JSON with an issuer.</summary>
    Task<OidcMetadata> FetchAsync(string discoveryUrl, CancellationToken ct);
}

/// <summary>Port: can the Quiltt API be reached from this server? One anonymous request; the server key is never sent (Quiltt has no read-only credential check).</summary>
internal interface IQuilttProbe
{
    /// <summary>Throws <see cref="SetupProbeException"/> when Quiltt cannot be reached or answers with a server error.</summary>
    Task ProbeAsync(CancellationToken ct);
}

internal sealed record DatabaseRoleInfo(string CurrentUser, bool IsSuperuser, bool BypassesRowLevelSecurity);

/// <summary>Port: what role the ledger connection runs as (read-only catalog query).</summary>
internal interface IDatabaseProbe
{
    Task<DatabaseRoleInfo> InspectAsync(CancellationToken ct);
}

/// <summary>Port: what the billing configuration validator says if <c>Billing:Mode</c> were Enabled (an invalid Enabled configuration stops the API from starting, so the wizard checks first).</summary>
internal interface ISetupBillingCheck
{
    /// <param name="pending">Configuration the API would run with after a restart: the values the operator saved (environment values already win), keyed by configuration key.</param>
    IReadOnlyList<string> ProblemsIfEnabled(IReadOnlyDictionary<string, string?> pending);
}
