namespace FlowLedger.Infrastructure.Persistence.Entities;

/// <summary>
/// Per-step state of the operator setup wizard (#297): status, when it last verified, the last failure text. Host-wide (the wizard configures the
/// installation, not a tenant); reached only through <see cref="HostDb"/>. Nothing secret is ever written here.
/// </summary>
internal sealed class SetupStepRecord
{
    public string StepId { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public DateTimeOffset? LastVerifiedUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset UpdatedUtc { get; private set; }

    private SetupStepRecord() { }

    public static SetupStepRecord Create(string stepId, string status, DateTimeOffset? lastVerifiedUtc, string? lastError, DateTimeOffset now)
    {
        var record = new SetupStepRecord { StepId = stepId };
        record.Apply(status, lastVerifiedUtc, lastError, now);
        return record;
    }

    public void Apply(string status, DateTimeOffset? lastVerifiedUtc, string? lastError, DateTimeOffset now)
    {
        Status = status;
        LastVerifiedUtc = lastVerifiedUtc;
        LastError = lastError is { Length: > 600 } ? lastError[..600] : lastError;
        UpdatedUtc = now;
    }
}

/// <summary>
/// One persisted wizard value, keyed by the configuration key it feeds. A secret is stored as a SecretBox v2 envelope bound to its key (so it cannot be
/// moved to another row) and is never returned by any API. Host-wide; reached only through <see cref="HostDb"/>.
/// </summary>
internal sealed class SetupValueRecord
{
    public string ConfigKey { get; private set; } = string.Empty;
    public string StepId { get; private set; } = string.Empty;
    public string Value { get; private set; } = string.Empty;
    public bool IsSecret { get; private set; }
    public DateTimeOffset UpdatedUtc { get; private set; }

    private SetupValueRecord() { }

    public static SetupValueRecord Create(string configKey, string stepId, string value, bool isSecret, DateTimeOffset now)
    {
        var record = new SetupValueRecord { ConfigKey = configKey };
        record.Apply(stepId, value, isSecret, now);
        return record;
    }

    public void Apply(string stepId, string value, bool isSecret, DateTimeOffset now)
    {
        StepId = stepId;
        Value = value;
        IsSecret = isSecret;
        UpdatedUtc = now;
    }
}
