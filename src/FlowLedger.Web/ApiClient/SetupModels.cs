namespace FlowLedger.Web.ApiClient;

/// <summary>One wizard field. A secret never has a <see cref="Value"/>: only <see cref="IsSet"/>.</summary>
public sealed class SetupFieldDto
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Kind { get; init; } = "Text";
    public string ConfigKey { get; init; } = "";
    public string EnvironmentName { get; init; } = "";
    public bool Required { get; init; }
    public string? Help { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    public string? Placeholder { get; init; }
    public string? Value { get; init; }
    public bool IsSet { get; init; }
    public string Source { get; init; } = "none";
    public bool Locked { get; init; }
    public string Applies { get; init; } = "environment";

    public bool IsSecret => Kind == "Secret";
}

public sealed class SetupKeyDto
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string ConfigKey { get; init; } = "";
    public string EnvironmentName { get; init; } = "";
    public string Description { get; init; } = "";
    public bool PresentOnHost { get; init; }
    public string? GeneratedKeyId { get; init; }
    public bool BackupConfirmed { get; init; }
    public bool Optional { get; init; }
}

public sealed class SetupLinkDto
{
    public string Label { get; init; } = "";
    public string Url { get; init; } = "";
}

public sealed class SetupDisplayDto
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public string? Help { get; init; }
}

public sealed class SetupStepDto
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Group { get; init; } = "";
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> Help { get; init; } = [];
    public string Kind { get; init; } = "Standard";
    public bool Optional { get; init; }
    public IReadOnlyList<string> Requires { get; init; } = [];
    public bool Blocked { get; init; }
    public string Status { get; init; } = "NotStarted";
    public DateTimeOffset? LastVerifiedUtc { get; init; }
    public string? Message { get; init; }
    public DateTimeOffset? UpdatedUtc { get; init; }
    public bool RestartRequired { get; init; }
    public IReadOnlyList<SetupFieldDto> Fields { get; init; } = [];
    public IReadOnlyList<SetupLinkDto> Links { get; init; } = [];
    public IReadOnlyList<SetupDisplayDto> Displays { get; init; } = [];
    public string? Mode { get; init; }
    public bool LiveConfirmed { get; init; }
    public IReadOnlyList<SetupKeyDto> Keys { get; init; } = [];

    /// <summary>The stored live provider check (non-secret, dated); null on steps with no live check.</summary>
    public SetupLiveCheckDto? LiveCheck { get; init; }
}

public sealed class SetupCheckDto
{
    public string Name { get; init; } = "";
    /// <summary>"pass", "fail" or "note" (something only the provider can prove).</summary>
    public string Outcome { get; init; } = "note";
    public string Detail { get; init; } = "";
}

public sealed class SetupLiveCheckDto
{
    /// <summary>"notrun", "passed" or "failed".</summary>
    public string Status { get; init; } = "notrun";
    public DateTimeOffset? CheckedUtc { get; init; }
    public string? Detail { get; init; }
    public IReadOnlyList<SetupCheckDto> Checks { get; init; } = [];
}

public sealed class SetupGateDto
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Ready { get; init; }
    public IReadOnlyList<string> Missing { get; init; } = [];
}

public sealed class SetupOverviewDto
{
    public IReadOnlyList<SetupStepDto> Steps { get; init; } = [];
    public int VerifiedCount { get; init; }
    public int TotalCount { get; init; }
    public string? NextStepId { get; init; }
    public bool CanStoreSecrets { get; init; }
    public bool RestartRequired { get; init; }
    public string? PublicBaseUrl { get; init; }
    public IReadOnlyList<SetupGateDto> Gates { get; init; } = [];
}

public sealed class SetupVerifyOutcomeDto
{
    public SetupStepDto Step { get; init; } = new();
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<SetupCheckDto>? Checks { get; init; }
}

public sealed class SetupProvisionActionDto
{
    public string Target { get; init; } = "";
    public string Operation { get; init; } = "";
    public string Detail { get; init; } = "";
}

public sealed class SetupProvisionOutcomeDto
{
    public bool DryRun { get; init; }
    public bool Ok { get; init; }
    public string Mode { get; init; } = "";
    public string Summary { get; init; } = "";
    public IReadOnlyList<SetupProvisionActionDto> Actions { get; init; } = [];
    public IReadOnlyList<string> SavedFields { get; init; } = [];
    public SetupVerifyOutcomeDto? Verification { get; init; }
}

public sealed class SetupTestEmailOutcomeDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
}

public sealed class SetupDnsCheckDto
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? Found { get; init; }
}

public sealed class SetupDnsRecordDto
{
    public string Type { get; init; } = "";
    public string Host { get; init; } = "";
    public string Fqdn { get; init; } = "";
    public string Value { get; init; } = "";
    public string Purpose { get; init; } = "";
}

public sealed class SetupDnsReportDto
{
    public string Domain { get; init; } = "";
    public string? Provider { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<SetupDnsCheckDto> Checks { get; init; } = [];
    public IReadOnlyList<SetupDnsRecordDto> Records { get; init; } = [];
}

/// <summary>A generated key, returned exactly once by the API. Hold it only as long as the operator needs to save it.</summary>
public sealed class SetupGeneratedKeyDto
{
    public string Purpose { get; init; } = "";
    public string EnvironmentName { get; init; } = "";
    public string Value { get; init; } = "";
    public string KeyId { get; init; } = "";
}

public sealed class SetupModeOutcomeDto
{
    public SetupOverviewDto Overview { get; init; } = new();
    public bool RestartRequired { get; init; }
    public IReadOnlyList<string> EnvironmentLines { get; init; } = [];
}

// -- Onboarding hub (#338): every step and rehearsal in dependency order with the one next action --

/// <summary>Where one click takes the operator. <see cref="Route"/> is relative to the web app (<c>/setup?step=smtp</c>).</summary>
public sealed class SetupHubActionDto
{
    public string Label { get; init; } = "";
    public string Route { get; init; } = "/setup";
}

public sealed class SetupHubBlockerDto
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
}

/// <summary>One step or rehearsal. <see cref="Status"/> is verified, in-progress, failed, blocked, not-started or optional.</summary>
public sealed class SetupHubItemDto
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "step";
    public int Order { get; init; }
    public string Title { get; init; } = "";
    public string Group { get; init; } = "";
    public string Status { get; init; } = "not-started";
    public bool Optional { get; init; }
    public string Detail { get; init; } = "";
    public IReadOnlyList<SetupHubBlockerDto> BlockedBy { get; init; } = [];
    public SetupHubActionDto Action { get; init; } = new();
    public bool IsNext { get; init; }
}

public sealed class SetupHubNextDto
{
    public string ItemId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Why { get; init; } = "";
    public SetupHubActionDto Action { get; init; } = new();
}

public sealed class SetupHubDto
{
    public IReadOnlyList<SetupHubItemDto> Items { get; init; } = [];
    public int VerifiedCount { get; init; }
    public int TotalCount { get; init; }
    public int RehearsalsPassed { get; init; }
    public int RehearsalsTotal { get; init; }
    public string Headline { get; init; } = "";
    public SetupHubNextDto? Next { get; init; }
    public IReadOnlyList<SetupGateDto> Gates { get; init; } = [];
}

// -- Pre-flight rehearsals hub (#338) --

/// <summary>One rehearsal as the hub shows it. <see cref="State"/> is not-run, passed, failed or not-applicable.</summary>
public sealed class RehearsalStageDto
{
    public string Id { get; init; } = "";
    public int Order { get; init; }
    public string Title { get; init; } = "";
    public string State { get; init; } = "not-run";
    public DateTimeOffset? DateUtc { get; init; }
    public string Detail { get; init; } = "";
    public string? Prerequisite { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public sealed class RehearsalOverviewDto
{
    public IReadOnlyList<RehearsalStageDto> Stages { get; init; } = [];
    public int PassedCount { get; init; }
    public int TotalCount { get; init; }
}

public sealed class EscrowRehearsalOutcomeDto
{
    public bool Proven { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<string> Lines { get; init; } = [];
    public RehearsalOverviewDto Overview { get; init; } = new();
}

public sealed class DuplicateTenantDto
{
    public Guid Id { get; init; }
    public string Status { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public int Logins { get; init; }
    public IReadOnlyList<string> Emails { get; init; } = [];
    public DateTimeOffset? LastLoginUtc { get; init; }
    public int Accounts { get; init; }
    public int Transactions { get; init; }
    public bool IsHousehold { get; init; }
    public bool InMirroredPair { get; init; }
    public bool Recommended { get; init; }
    public bool Removable { get; init; }
    public string? ConfirmationToken { get; init; }
}

public sealed class DuplicatePairDto
{
    public Guid TenantA { get; init; }
    public Guid TenantB { get; init; }
    public int RowsA { get; init; }
    public int RowsB { get; init; }
    public int Matched { get; init; }
    public double Coverage { get; init; }
    public bool MatchesAdr { get; init; }
}

public sealed class DuplicateBackupDto
{
    public DateTimeOffset? FinishedUtc { get; init; }
    public bool Verified { get; init; }
    public bool Fresh { get; init; }
    public int? AgeMinutes { get; init; }
}

public sealed class DuplicateDetectionDto
{
    public IReadOnlyList<DuplicateTenantDto> Tenants { get; init; } = [];
    public IReadOnlyList<DuplicatePairDto> Pairs { get; init; } = [];
    public string Reasoning { get; init; } = "";
    public int ExpectedMirrorRows { get; init; }
    public string Scope { get; init; } = "";
    public DuplicateBackupDto Backup { get; init; } = new();
    public RehearsalOverviewDto Overview { get; init; } = new();
}

public sealed class DuplicateSnapshotOutcomeDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public DuplicateBackupDto Backup { get; init; } = new();
    public RehearsalOverviewDto Overview { get; init; } = new();
}

public sealed class DuplicateRemovalOutcomeDto
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public int Rows { get; init; }
    public int Files { get; init; }
    public int? TransactionsRemaining { get; init; }
    public RehearsalOverviewDto Overview { get; init; } = new();
}
