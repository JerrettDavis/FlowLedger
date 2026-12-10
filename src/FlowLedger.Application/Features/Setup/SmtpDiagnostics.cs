using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;

namespace FlowLedger.Application.Features.Setup;

/// <param name="Connection">Host, port, STARTTLS and credentials, as the probe uses them.</param>
internal sealed record SmtpTestMessage(SmtpProbeRequest Connection, string FromAddress, string? FromName, string To, string Subject, string Body)
{
    public override string ToString() => "SmtpTestMessage { credentials redacted }";
}

/// <summary>Port: sends one plain-text message through the configured server. Used only by the operator's explicit "send a test email" action.</summary>
internal interface ISmtpTestSender
{
    /// <summary>Throws <see cref="SetupProbeException"/> with an actionable message (never the password) when the server cannot be reached, refuses the login or refuses the message.</summary>
    Task SendAsync(SmtpTestMessage message, CancellationToken ct);
}

/// <summary>Port: TXT lookups for the DNS check. Returns every TXT string at the name (long records already joined); empty when the name or record does not exist.</summary>
internal interface IDnsTxtResolver
{
    /// <summary>Throws <see cref="SetupProbeException"/> when the resolver cannot be reached or answers with a failure (not for "no such name").</summary>
    Task<IReadOnlyList<string>> LookupTxtAsync(string name, CancellationToken ct);
}

internal sealed record SmtpTestSendOutcome(bool Ok, string Message);

/// <summary>A record for the operator to add at their DNS host. <see cref="Host"/> is relative to the zone ("@" for the domain itself) and <see cref="Fqdn"/> is the full name.</summary>
internal sealed record DnsRecordSuggestion(string Type, string Host, string Fqdn, string Value, string Purpose);

/// <param name="Status">pass, warn, fail or info.</param>
internal sealed record SmtpDnsCheck(string Name, string Status, string Detail, string? Found);

internal sealed record SmtpDnsReport(string Domain, string? Provider, string Summary, IReadOnlyList<SmtpDnsCheck> Checks, IReadOnlyList<DnsRecordSuggestion> Records);

/// <summary>The SMTP connection settings as the wizard stores them, shared by the verifier and the test-send so both apply the same rules.</summary>
internal sealed record SmtpSettings(string Host, int Port, bool StartTls, string? UserName, string? Password, string? FromAddress, string? FromName)
{
    public SmtpProbeRequest Connection => new(Host, Port, StartTls, UserName, Password);

    /// <summary>Reads the step's field values (by field key). The second item is what to fix, or null.</summary>
    public static (SmtpSettings? Settings, string? Problem) From(Func<string, string?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value("host")))
        {
            return (null, "Set the SMTP host first.");
        }

        var host = value("host")!.Trim();
        var port = int.TryParse(value("port"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 587;
        var startTls = !string.Equals(value("starttls"), "false", StringComparison.OrdinalIgnoreCase);
        var user = string.IsNullOrWhiteSpace(value("username")) ? null : value("username")!.Trim();
        var password = string.IsNullOrWhiteSpace(value("password")) ? null : value("password")!.Trim();

        if (!startTls && port != 465 && (user is not null || password is not null))
        {
            return (null, "Credentials without STARTTLS would travel in clear text. Turn STARTTLS on, or use port 465 (implicit TLS).");
        }

        if (user is not null && password is null)
        {
            return (null, "A user name is set but no password. Set the password, or clear the user name for a relay that needs no login.");
        }

        var from = string.IsNullOrWhiteSpace(value("from")) ? null : value("from")!.Trim();
        var fromName = string.IsNullOrWhiteSpace(value("fromname")) ? null : value("fromname")!.Trim();
        return (new SmtpSettings(host, port, startTls, user, password, from, fromName), null);
    }
}

/// <summary>
/// The SMTP step's two extras (#338): a real test message to an address the operator names, and a DNS check of the From domain's SPF, DKIM and DMARC that
/// ends in records to copy and paste. Neither runs unless the operator asks, neither changes the Email step's state (DNS propagation is slow and a test mail proves
/// delivery, not the connection settings, so the step's own Verify stays the gate); each records only a non-secret status, date and one-line detail for the pre-flight rehearsals hub (#338), and no message, error or report carries the SMTP password.
/// </summary>
internal sealed partial class SmtpDiagnosticsService(ISetupStore store, ISetupHost host, ISmtpTestSender sender, IDnsTxtResolver dns, TimeProvider clock)
{
    /// <summary>Sender-side providers and the SPF mechanism each documents for its own sending addresses.</summary>
    internal static readonly IReadOnlyList<SpfProvider> Providers =
    [
        new("postmarkapp.com", "Postmark", "include:spf.mtasv.net"),
        new("amazonaws.com", "Amazon SES", "include:amazonses.com"),
        new("mailgun.org", "Mailgun", "include:mailgun.org"),
        new("sendgrid.net", "SendGrid", "include:sendgrid.net"),
        new("office365.com", "Microsoft 365", "include:spf.protection.outlook.com"),
        new("outlook.com", "Microsoft 365", "include:spf.protection.outlook.com"),
        new("gmail.com", "Google Workspace", "include:_spf.google.com"),
        new("googlemail.com", "Google Workspace", "include:_spf.google.com"),
        new("brevo.com", "Brevo", "include:spf.brevo.com"),
        new("sendinblue.com", "Brevo", "include:spf.brevo.com"),
        new("mailjet.com", "Mailjet", "include:spf.mailjet.com"),
        new("sparkpostmail.com", "SparkPost", "include:sparkpostmail.com"),
        new("zoho.com", "Zoho Mail", "include:zoho.com"),
        new("resend.com", "Resend", "include:amazonses.com"),
    ];

    internal sealed record SpfProvider(string HostSuffix, string Name, string Include);

    /// <summary>Selectors providers commonly use; tried when the operator does not name one.</summary>
    internal static readonly IReadOnlyList<string> CommonDkimSelectors =
        ["default", "selector1", "selector2", "google", "s1", "s2", "k1", "k2", "pm", "mail", "smtp", "mandrill", "resend", "scph0123"];

    private static readonly string[] MailboxProviders = ["gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "yahoo.com", "icloud.com", "proton.me", "protonmail.com", "aol.com"];

    [GeneratedRegex("^[A-Za-z0-9._-]{1,63}$", RegexOptions.None, 200)]
    private static partial Regex SelectorPattern();

    [GeneratedRegex(@"(?<all>[~\-?+]all)\s*$", RegexOptions.IgnoreCase, 200)]
    private static partial Regex SpfAllPattern();

    public async Task<SetupResult<SmtpTestSendOutcome>> SendTestAsync(string? to, CancellationToken ct)
    {
        var recipient = to?.Trim();
        if (string.IsNullOrEmpty(recipient) || recipient.Any(char.IsControl) || recipient.Contains(',', StringComparison.Ordinal) || recipient.Contains(';', StringComparison.Ordinal)
            || !MailAddress.TryCreate(recipient, out var parsed) || !string.Equals(parsed.Address, recipient, StringComparison.OrdinalIgnoreCase))
        {
            return SetupResult<SmtpTestSendOutcome>.Fail(400, "Recipient not valid", "Enter one email address to send the test to.");
        }

        var (settings, problem) = await ReadSettingsAsync(ct);
        if (settings is null)
        {
            return SetupResult<SmtpTestSendOutcome>.Fail(400, "Email settings incomplete", problem);
        }

        if (settings.FromAddress is null)
        {
            return SetupResult<SmtpTestSendOutcome>.Fail(400, "Email settings incomplete", "Set the From address first.");
        }

        var body = $"This is a test message from the FlowLedger setup wizard, sent {clock.GetUtcNow().ToString("u", CultureInfo.InvariantCulture)} through {settings.Host}:{settings.Port.ToString(CultureInfo.InvariantCulture)}.\n\n" +
                   "If you are reading it, outgoing email works. Nothing else was changed. Check that it did not land in spam: if it did, finish the SPF, DKIM and DMARC records from the DNS check.\n";
        try
        {
            await sender.SendAsync(new SmtpTestMessage(settings.Connection, settings.FromAddress, settings.FromName, recipient, "FlowLedger test email", body), ct);
        }
        catch (SetupProbeException ex)
        {
            var failure = Mask(ex.Message, settings.Password);
            await RecordAsync("send", false, failure, ct);
            return SetupResult<SmtpTestSendOutcome>.Success(new SmtpTestSendOutcome(false, failure));
        }

        // The recipient address is not recorded (it is an operator's own mailbox, but the hub needs only the outcome).
        await RecordAsync("send", true, "A test email was accepted by the server.", ct);
        return SetupResult<SmtpTestSendOutcome>.Success(new SmtpTestSendOutcome(true,
            $"Sent a test message to {recipient}. The server accepted it; delivery can still take a moment, and check the spam folder too."));
    }

    public async Task<SetupResult<SmtpDnsReport>> CheckDnsAsync(string? dkimSelector, CancellationToken ct)
    {
        var selector = string.IsNullOrWhiteSpace(dkimSelector) ? null : dkimSelector.Trim();
        if (selector is not null && !SelectorPattern().IsMatch(selector))
        {
            return SetupResult<SmtpDnsReport>.Fail(400, "Selector not valid", "A DKIM selector is letters, digits, dots, dashes and underscores (for example selector1).");
        }

        var (settings, problem) = await ReadSettingsAsync(ct);
        if (settings is null)
        {
            return SetupResult<SmtpDnsReport>.Fail(400, "Email settings incomplete", problem);
        }

        var at = settings.FromAddress?.LastIndexOf('@') ?? -1;
        if (settings.FromAddress is null || at < 1 || at == settings.FromAddress.Length - 1)
        {
            return SetupResult<SmtpDnsReport>.Fail(400, "Email settings incomplete", "Set a From address (name@your-domain) first: the checks are for its domain.");
        }

        var domain = settings.FromAddress[(at + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        var provider = Providers.FirstOrDefault(p => settings.Host.EndsWith(p.HostSuffix, StringComparison.OrdinalIgnoreCase));
        var checks = new List<SmtpDnsCheck>();
        var records = new List<DnsRecordSuggestion>();

        if (MailboxProviders.Contains(domain, StringComparer.Ordinal))
        {
            checks.Add(new SmtpDnsCheck("From domain", "fail",
                $"{domain} is a mailbox provider's domain; you cannot publish SPF, DKIM or DMARC records for it, so mail from it is likely to be rejected or filed as spam. Send from an address on a domain you own.", null));
            return await RecordDnsAsync(Report(domain, provider?.Name, checks, records), ct);
        }

        try
        {
            await CheckSpfAsync(domain, settings.Host, provider, checks, records, ct);
            await CheckDkimAsync(domain, selector, checks, ct);
            await CheckDmarcAsync(domain, checks, records, ct);
        }
        catch (SetupProbeException ex)
        {
            checks.Add(new SmtpDnsCheck("DNS lookup", "fail", ex.Message, null));
        }

        return await RecordDnsAsync(Report(domain, provider?.Name, checks, records), ct);
    }

    private async Task CheckSpfAsync(string domain, string smtpHost, SpfProvider? provider, List<SmtpDnsCheck> checks, List<DnsRecordSuggestion> records, CancellationToken ct)
    {
        var spf = (await dns.LookupTxtAsync(domain, ct)).Where(t => t.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase)).ToList();
        var mechanism = provider?.Include ?? $"a:{smtpHost}";
        var purpose = provider is not null
            ? $"SPF: authorises {provider.Name} to send mail for {domain}."
            : $"SPF: authorises {smtpHost} to send mail for {domain}. This only works if that server sends from its own address; if your provider documents an include: for SPF, use that instead.";

        if (spf.Count == 0)
        {
            checks.Add(new SmtpDnsCheck("SPF", "fail", $"{domain} has no SPF record. Receivers cannot tell that {smtpHost} may send for it.", null));
            records.Add(new DnsRecordSuggestion("TXT", "@", domain, $"v=spf1 {mechanism} ~all", purpose));
            return;
        }

        if (spf.Count > 1)
        {
            checks.Add(new SmtpDnsCheck("SPF", "fail", $"{domain} publishes {spf.Count.ToString(CultureInfo.InvariantCulture)} SPF records; receivers treat that as an error. Merge them into one record.", string.Join(" | ", spf)));
            return;
        }

        var current = spf[0].Trim();
        var tokens = current.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var mentions = tokens.Any(t => string.Equals(t, mechanism, StringComparison.OrdinalIgnoreCase)) || (provider is null && current.Contains(smtpHost, StringComparison.OrdinalIgnoreCase));
        if (!mentions)
        {
            var merged = SpfAllPattern().IsMatch(current)
                ? SpfAllPattern().Replace(current, mechanism + " ${all}")
                : $"{current} {mechanism} ~all";
            checks.Add(new SmtpDnsCheck("SPF", "warn", $"{domain} has an SPF record but it does not mention {(provider is null ? smtpHost : provider.Name)}. Replace it with the record below (your existing entries are kept).", current));
            records.Add(new DnsRecordSuggestion("TXT", "@", domain, merged, purpose));
            return;
        }

        var weak = tokens.Any(t => string.Equals(t, "+all", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "?all", StringComparison.OrdinalIgnoreCase));
        checks.Add(weak
            ? new SmtpDnsCheck("SPF", "warn", "The SPF record allows everyone (+all or ?all). End it with ~all (or -all once everything is aligned).", current)
            : new SmtpDnsCheck("SPF", "pass", "SPF is published and includes the sending server.", current));
    }

    private async Task CheckDkimAsync(string domain, string? selector, List<SmtpDnsCheck> checks, CancellationToken ct)
    {
        var found = new List<(string Selector, string Record)>();
        foreach (var candidate in selector is null ? CommonDkimSelectors : [selector])
        {
            var txt = (await dns.LookupTxtAsync($"{candidate}._domainkey.{domain}", ct)).FirstOrDefault(t => t.Contains("p=", StringComparison.OrdinalIgnoreCase));
            if (txt is not null)
            {
                found.Add((candidate, txt));
            }
        }

        if (found.Count > 0)
        {
            checks.Add(new SmtpDnsCheck("DKIM", "pass",
                $"DKIM key published for selector {string.Join(", ", found.Select(f => f.Selector))}. Check that this is the selector your provider signs with.",
                Trim(found[0].Record)));
            return;
        }

        checks.Add(new SmtpDnsCheck("DKIM", selector is null ? "warn" : "fail",
            selector is null
                ? $"No DKIM key found at the usual selectors for {domain}. DKIM keys are generated by your email provider (it holds the private half), so FlowLedger cannot write this record for you: add the domain in your provider's dashboard, copy the record it shows (host looks like <selector>._domainkey.{domain}), add it at your DNS host, then enter the selector here and check again."
                : $"No DKIM key at {selector}._domainkey.{domain}. Check the selector and that the record was added exactly as your provider shows it (some providers give a CNAME).",
            null));
    }

    private async Task CheckDmarcAsync(string domain, List<SmtpDnsCheck> checks, List<DnsRecordSuggestion> records, CancellationToken ct)
    {
        var name = "_dmarc." + domain;
        var dmarc = (await dns.LookupTxtAsync(name, ct)).FirstOrDefault(t => t.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase));
        var inherited = false;
        var labels = domain.Split('.');
        if (dmarc is null && labels.Length > 2)
        {
            dmarc = (await dns.LookupTxtAsync("_dmarc." + string.Join('.', labels.Skip(1)), ct)).FirstOrDefault(t => t.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase));
            inherited = dmarc is not null;
        }

        if (dmarc is null)
        {
            checks.Add(new SmtpDnsCheck("DMARC", "fail", $"{domain} has no DMARC policy. Gmail and Yahoo now expect one from anyone who sends in bulk. Start in monitor mode with the record below.", null));
            records.Add(new DnsRecordSuggestion("TXT", "_dmarc", name, "v=DMARC1; p=none; adkim=r; aspf=r",
                "DMARC: monitor-only to begin with. Once mail passes SPF and DKIM, change p=none to p=quarantine, then p=reject. Add rua=mailto:you@your-domain to receive reports."));
            return;
        }

        var policy = dmarc.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Split('=', 2, StringSplitOptions.TrimEntries)).Where(p => p.Length == 2 && p[0].Equals("p", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1].ToLowerInvariant()).FirstOrDefault();
        var where = inherited ? " (inherited from the parent domain)" : string.Empty;
        checks.Add(policy is "quarantine" or "reject"
            ? new SmtpDnsCheck("DMARC", "pass", $"DMARC policy is {policy}{where}.", dmarc)
            : new SmtpDnsCheck("DMARC", "info", $"DMARC is published{where} in monitor mode (p={policy ?? "none"}). That is fine to start; move to p=quarantine once SPF and DKIM pass.", dmarc));
    }

    /// <summary>Records a send result for the pre-flight rehearsals hub (non-secret: status, date and a one-line detail).</summary>
    private Task RecordAsync(string kind, bool ok, string detail, CancellationToken ct) =>
        RehearsalFlags.RecordAsync(store, RehearsalStages.Smtp, clock.GetUtcNow(),
        [
            ($"{kind}-status", ok ? RehearsalState.Passed : RehearsalState.Failed),
            ($"{kind}-date", RehearsalFlags.Date(clock.GetUtcNow())),
            ($"{kind}-detail", detail),
        ], ct);

    private async Task<SetupResult<SmtpDnsReport>> RecordDnsAsync(SmtpDnsReport report, CancellationToken ct)
    {
        var status = report.Checks.Any(c => c.Status == "fail") ? "fail" : report.Checks.Any(c => c.Status == "warn") ? "warn" : "pass";
        await RehearsalFlags.RecordAsync(store, RehearsalStages.Smtp, clock.GetUtcNow(),
        [
            ("dns-status", status),
            ("dns-date", RehearsalFlags.Date(clock.GetUtcNow())),
            ("dns-detail", report.Summary),
        ], ct);
        return SetupResult<SmtpDnsReport>.Success(report);
    }

    private static SmtpDnsReport Report(string domain, string? provider, List<SmtpDnsCheck> checks, List<DnsRecordSuggestion> records)
    {
        var failed = checks.Count(c => c.Status == "fail");
        var warned = checks.Count(c => c.Status == "warn");
        var summary = failed == 0 && warned == 0
            ? $"SPF, DKIM and DMARC look right for {domain}."
            : $"{(failed + warned).ToString(CultureInfo.InvariantCulture)} item(s) need attention for {domain}." + (records.Count > 0 ? " Add the records below at your DNS host, wait for them to propagate, then check again." : string.Empty);
        return new SmtpDnsReport(domain, provider, summary, checks, records);
    }

    private async Task<(SmtpSettings? Settings, string? Problem)> ReadSettingsAsync(CancellationToken ct)
    {
        var step = SetupRegistry.Find(SetupRegistry.Smtp)!;
        var values = (await store.LoadValuesAsync(ct)).ToDictionary(v => v.ConfigKey, StringComparer.Ordinal);
        string? Effective(string fieldKey)
        {
            var configKey = step.Fields.Single(f => f.Key == fieldKey).ConfigKey;
            return host.EnvironmentValue(configKey) is { Length: > 0 } env ? env : values.TryGetValue(configKey, out var v) ? v.Value : null;
        }

        return SmtpSettings.From(Effective);
    }

    private static string Trim(string value) => value.Length > 120 ? value[..120] + "..." : value;

    private static string Mask(string message, string? secret) =>
        string.IsNullOrEmpty(secret) || secret.Length < 4 ? message : message.Replace(secret, "***", StringComparison.Ordinal);
}
