using System.Net.Mail;

namespace FlowLedger.Identity;

/// <summary>
/// SMTP settings for the account email sender (section <c>Email:Smtp</c>). The sender is used only when <see cref="Host"/> is set; with the section absent
/// nothing changes (the Development logging stub stays, and outside Development sign-up refuses to start without a real sender).
/// </summary>
internal sealed class SmtpOptions
{
    public const string SectionName = "Email:Smtp";

    public string? Host { get; set; }

    /// <summary>587 (STARTTLS submission) by default; 465 uses implicit TLS.</summary>
    public int Port { get; set; } = 587;

    public string? UserName { get; set; }

    /// <summary>Prefer <see cref="PasswordFile"/> (a mounted secret) over putting the password in configuration.</summary>
    public string? Password { get; set; }

    /// <summary>Path of a file holding the password (Docker / Kubernetes secret). Read once at startup; trailing newlines are trimmed.</summary>
    public string? PasswordFile { get; set; }

    public string? FromAddress { get; set; }

    public string FromName { get; set; } = "FlowLedger";

    /// <summary>Require STARTTLS (default). <c>false</c> sends in clear text and is only accepted without credentials (a local test relay).</summary>
    public bool StartTls { get; set; } = true;

    /// <summary>Capacity of the background queue. When it is full a new email is dropped (and logged) instead of blocking the request.</summary>
    public int QueueCapacity { get; set; } = 256;

    /// <summary>Total attempts per email (first try included).</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>Delay before the second attempt; it doubles for each further one.</summary>
    public int RetryBaseDelaySeconds { get; set; } = 5;

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Off by default. On: emails go through a table in the identity database instead of the in-memory queue, so a restart loses nothing and every instance
    /// shares the work (#313). All instances must then share the data-protection key ring (<c>DataProtection:KeyPath</c>), which encrypts the stored links.
    /// </summary>
    public bool DurableOutbox { get; set; }

    /// <summary>Durable outbox: how often an idle worker looks for due emails.</summary>
    public int OutboxPollSeconds { get; set; } = 5;

    /// <summary>Durable outbox: days a sent or dead row (without its body) is kept before it is deleted.</summary>
    public int OutboxRetentionDays { get; set; } = 7;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host);

    public bool UsesImplicitTls => Port == 465;

    public TimeSpan RetryBaseDelay => TimeSpan.FromSeconds(Math.Max(0, RetryBaseDelaySeconds));

    /// <summary>Everything wrong with these settings (empty when valid). Messages never contain the password.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!IsConfigured)
        {
            errors.Add($"{SectionName}:Host is required.");
        }

        if (Port is < 1 or > 65535)
        {
            errors.Add($"{SectionName}:Port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(FromAddress) || !MailAddress.TryCreate(FromAddress.Trim(), out var from) || from.Address != FromAddress.Trim())
        {
            errors.Add($"{SectionName}:FromAddress must be a valid email address.");
        }

        if (!string.IsNullOrEmpty(Password) && !string.IsNullOrEmpty(PasswordFile))
        {
            errors.Add($"Set only one of {SectionName}:Password and {SectionName}:PasswordFile.");
        }

        if (!string.IsNullOrEmpty(PasswordFile) && !File.Exists(PasswordFile))
        {
            errors.Add($"{SectionName}:PasswordFile does not exist.");
        }

        var hasCredentials = !string.IsNullOrEmpty(UserName);
        if (hasCredentials && string.IsNullOrEmpty(Password) && string.IsNullOrEmpty(PasswordFile))
        {
            errors.Add($"{SectionName}:UserName is set but no password ({SectionName}:Password or PasswordFile) is.");
        }

        if (hasCredentials && !StartTls && !UsesImplicitTls)
        {
            errors.Add($"{SectionName}:StartTls=false would send the credentials in clear text; enable StartTls or use port 465.");
        }

        if (QueueCapacity is < 1 or > 100_000)
        {
            errors.Add($"{SectionName}:QueueCapacity must be between 1 and 100000.");
        }

        if (MaxAttempts is < 1 or > 10)
        {
            errors.Add($"{SectionName}:MaxAttempts must be between 1 and 10.");
        }

        if (TimeoutSeconds is < 1 or > 300)
        {
            errors.Add($"{SectionName}:TimeoutSeconds must be between 1 and 300.");
        }

        if (OutboxPollSeconds is < 1 or > 3600)
        {
            errors.Add($"{SectionName}:OutboxPollSeconds must be between 1 and 3600.");
        }

        if (OutboxRetentionDays is < 1 or > 365)
        {
            errors.Add($"{SectionName}:OutboxRetentionDays must be between 1 and 365.");
        }

        return errors;
    }

    /// <summary>Loads <see cref="PasswordFile"/> into <see cref="Password"/> (after <see cref="Validate"/> succeeded).</summary>
    public void ResolveSecrets()
    {
        if (!string.IsNullOrEmpty(PasswordFile))
        {
            Password = File.ReadAllText(PasswordFile).TrimEnd('\r', '\n');
        }
    }
}
