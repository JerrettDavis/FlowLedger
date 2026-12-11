namespace FlowLedger.Application.Features.Setup;

/// <summary>One field as the wizard shows it. <see cref="Value"/> is filled for non-secret fields only; a secret is only ever <see cref="IsSet"/>.</summary>
/// <param name="Source">"environment" (locked), "wizard" (persisted), "default" (an appsettings default) or "none".</param>
/// <param name="Applies">"api": takes effect on the API after a restart. "environment": the operator puts it in the environment of the hosts that read it.</param>
internal sealed record SetupFieldView(
    string Key,
    string Label,
    string Kind,
    string ConfigKey,
    string EnvironmentName,
    bool Required,
    string? Help,
    IReadOnlyList<string>? Choices,
    string? Placeholder,
    string? Value,
    bool IsSet,
    string Source,
    bool Locked,
    string Applies);

internal sealed record SetupKeyView(
    string Id,
    string Label,
    string ConfigKey,
    string EnvironmentName,
    string Description,
    bool PresentOnHost,
    string? GeneratedKeyId,
    bool BackupConfirmed,
    bool Optional);

internal sealed record SetupStepView(
    string Id,
    string Title,
    string Group,
    string Summary,
    IReadOnlyList<string> Help,
    string Kind,
    bool Optional,
    IReadOnlyList<string> Requires,
    bool Blocked,
    string Status,
    DateTimeOffset? LastVerifiedUtc,
    string? Message,
    DateTimeOffset? UpdatedUtc,
    bool RestartRequired,
    IReadOnlyList<SetupFieldView> Fields,
    IReadOnlyList<SetupLink> Links,
    IReadOnlyList<SetupDisplay> Displays,
    string? Mode,
    bool LiveConfirmed,
    IReadOnlyList<SetupKeyView> Keys,
    SetupLiveCheckView? LiveCheck = null);

/// <summary>
/// The stored result of a provider's live check (SimpleFIN, MX, Quiltt, Turnstile, social sign-in): non-secret flags with the date. <see cref="Status"/> is
/// "notrun", "passed" or "failed". Present only on steps that support a live check.
/// </summary>
internal sealed record SetupLiveCheckView(string Status, DateTimeOffset? CheckedUtc, string? Detail, IReadOnlyList<SetupCheck> Checks);

/// <summary>Whether one mode may be switched on, and what is missing.</summary>
internal sealed record SetupGate(string Id, string Label, bool Ready, IReadOnlyList<string> Missing);

internal sealed record SetupOverview(
    IReadOnlyList<SetupStepView> Steps,
    int VerifiedCount,
    int TotalCount,
    string? NextStepId,
    bool CanStoreSecrets,
    bool RestartRequired,
    string? PublicBaseUrl,
    IReadOnlyList<SetupGate> Gates);

internal sealed record SetupVerifyOutcome(SetupStepView Step, bool Ok, string Message, IReadOnlyList<SetupCheck>? Checks = null);

/// <summary>The one time a generated key is returned. <see cref="Value"/> is never stored by the wizard and never returned again.</summary>
internal sealed record SetupGeneratedKey(string Purpose, string EnvironmentName, string Value, string KeyId);

internal sealed record SetupModeOutcome(SetupOverview Overview, bool RestartRequired, IReadOnlyList<string> EnvironmentLines);

/// <summary>A service outcome the endpoint maps to a status. No outcome carries a submitted value.</summary>
internal sealed record SetupResult<T>(T? Value, int Status, string? Title, string? Detail)
{
    public bool Ok => Status == 200;

    public static SetupResult<T> Success(T value) => new(value, 200, null, null);

    public static SetupResult<T> Fail(int status, string title, string? detail = null) => new(default, status, title, detail);
}
