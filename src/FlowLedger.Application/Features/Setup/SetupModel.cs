namespace FlowLedger.Application.Features.Setup;

/// <summary>How a wizard field is entered and shown.</summary>
internal enum SetupFieldKind
{
    /// <summary>Plain value; the current value is shown back to the operator.</summary>
    Text = 0,

    /// <summary>A secret: stored sealed, never returned by any API, shown only as "set".</summary>
    Secret = 1,

    /// <summary>One of <see cref="SetupField.Choices"/>.</summary>
    Choice = 2,
}

/// <summary>
/// Where a persisted value takes effect. Only <see cref="Api"/> values are fed back into the API host's configuration (an
/// <c>IConfigurationProvider</c> loaded at startup, below environment variables). <see cref="Environment"/> values belong to hosts that cannot read the
/// ledger database (the web host) or are read by several hosts at once (api + worker + web), so the wizard stores, verifies and displays them but the
/// operator still places them in the environment: a half-applied value (api sees it, web does not) would be worse than none.
/// </summary>
internal enum SetupApply
{
    Api = 0,
    Environment = 1,
}

/// <summary>What the wizard knows about one step.</summary>
internal enum SetupStepStatus
{
    NotStarted = 0,
    InProgress = 1,
    Verified = 2,
    Failed = 3,
}

/// <summary>Which wizard screen a step uses.</summary>
internal enum SetupStepKind
{
    /// <summary>Fields, then Verify.</summary>
    Standard = 0,

    /// <summary>Generate-and-show-once keys plus presence and database checks.</summary>
    Keys = 1,

    /// <summary>The go-live step: Signup and Billing modes behind the readiness gate.</summary>
    GoLive = 2,

    /// <summary>The pre-flight rehearsals hub: four staged actions with stored results (issue #338).</summary>
    Rehearsal = 3,
}

/// <param name="Key">Stable id inside the step (what the API and the UI send).</param>
/// <param name="ConfigKey">The configuration key it feeds (<c>Billing:Stripe:SecretKey</c>); the environment variable form replaces ':' with "__".</param>
internal sealed record SetupField(
    string Key,
    string Label,
    SetupFieldKind Kind,
    string ConfigKey,
    SetupApply Apply,
    bool Required = true,
    string? Help = null,
    IReadOnlyList<string>? Choices = null,
    string? Placeholder = null)
{
    public bool IsSecret => Kind == SetupFieldKind.Secret;

    /// <summary>The environment-variable spelling of <see cref="ConfigKey"/>.</summary>
    public string EnvironmentName => ConfigKey.Replace(":", "__", StringComparison.Ordinal);
}

internal sealed record SetupLink(string Label, string Url);

/// <summary>A read-only value the operator must copy somewhere else (a redirect URI, a webhook URL).</summary>
internal sealed record SetupDisplay(string Label, string Value, string? Help = null);

/// <summary>One step of the wizard, defined in code (see <see cref="SetupRegistry"/>): adding a provider is adding one of these.</summary>
/// <param name="Requires">Steps that must be verified first (the UI orders by this; the gate uses it).</param>
/// <param name="VerifierId">Which <see cref="ISetupVerifier"/> checks it; null for steps with nothing to check.</param>
internal sealed record SetupStepDefinition(
    string Id,
    string Title,
    string Group,
    string Summary,
    IReadOnlyList<string> Help,
    IReadOnlyList<SetupField> Fields,
    IReadOnlyList<SetupLink> Links,
    IReadOnlyList<string> Requires,
    string? VerifierId,
    Func<SetupContext, IReadOnlyList<SetupDisplay>>? Displays = null,
    SetupStepKind Kind = SetupStepKind.Standard,
    bool Optional = false);

/// <summary>What step definitions may compute displays from.</summary>
/// <param name="PublicBaseUrl">The effective public origin, no trailing slash; null when not set yet.</param>
internal sealed record SetupContext(string? PublicBaseUrl);

/// <summary>A key the keys step can generate.</summary>
internal sealed record SetupKeyPurpose(string Id, string Label, string ConfigKey, string Description, KeyShape Shape)
{
    public string EnvironmentName => ConfigKey.Replace(":", "__", StringComparison.Ordinal);
}

internal enum KeyShape
{
    /// <summary>32 random bytes, base64.</summary>
    Base64Bytes32 = 0,

    /// <summary>32 random bytes, lowercase hex (64 characters).</summary>
    Hex32 = 1,
}

/// <summary>A persisted value as the store hands it to the service. <see cref="Value"/> is plaintext and never leaves the service.</summary>
internal sealed record SetupStoredValue(string ConfigKey, string StepId, string? Value, bool IsSecret, DateTimeOffset UpdatedUtc);

/// <summary>Persisted per-step state.</summary>
internal sealed record SetupStepState(
    string StepId,
    SetupStepStatus Status,
    DateTimeOffset? LastVerifiedUtc,
    string? LastError,
    DateTimeOffset UpdatedUtc);

/// <summary>What a verifier returns. <see cref="Message"/> is shown to the operator: actionable, never a secret.</summary>
/// <param name="Mode">"test" or "live" when the step talks to a payment processor, else null.</param>
/// <param name="Checks">The individual checks behind a provider's live check (null for steps that report one line).</param>
internal sealed record SetupVerifyResult(bool Ok, string Message, string? Mode = null, IReadOnlyList<SetupCheck>? Checks = null);

/// <summary>One line of a live check. <see cref="Outcome"/> is "pass", "fail" or "note" (a note is something only the provider can prove, or a hint). Never carries a secret.</summary>
internal sealed record SetupCheck(string Name, string Outcome, string Detail)
{
    public const string Pass = "pass";
    public const string Fail = "fail";
    public const string Note = "note";
}

/// <summary>Everything a verifier may read. Values include secrets in memory only; verifiers must not echo them.</summary>
internal sealed record SetupVerifyContext(
    SetupStepDefinition Step,
    IReadOnlyDictionary<string, string?> Values,
    IReadOnlyDictionary<string, string?> Flags,
    bool LiveConfirmed,
    string? PublicBaseUrl)
{
    public string? Get(string fieldKey) => Values.TryGetValue(fieldKey, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}
