namespace FlowLedger.Web.Auth;

/// <summary>
/// Operator-editable legal content (#316), bound from <c>Legal:*</c>. FlowLedger ships only a clearly-marked TEMPLATE: it is not legal advice and
/// the operator must replace it. Every value is optional; nothing here is shown at all unless sign-up is available (see <see cref="LegalLinks"/>).
/// </summary>
internal sealed class LegalOptions
{
    public const string SectionName = "Legal";

    /// <summary>Legal name of whoever runs this instance (the controller of the data). Shown in the template.</summary>
    public string? OperatorName { get; set; }

    /// <summary>Where people send privacy and data requests.</summary>
    public string? ContactEmail { get; set; }

    /// <summary>External privacy policy (absolute http/https URL). When set, links go there and the built-in template is not used.</summary>
    public string? PrivacyUrl { get; set; }

    /// <summary>External terms of service (absolute http/https URL). When set, links go there and the built-in template is not used.</summary>
    public string? TermsUrl { get; set; }

    /// <summary>Plain-text replacement for the built-in privacy template (blank line = new paragraph). HTML-encoded when shown; no markup is interpreted.</summary>
    public string? PrivacyText { get; set; }

    /// <summary>Plain-text replacement for the built-in terms template (blank line = new paragraph). HTML-encoded when shown; no markup is interpreted.</summary>
    public string? TermsText { get; set; }

    /// <summary>Free text shown as "Last updated" (for example <c>2026-12-01</c>). Left blank, nothing is claimed.</summary>
    public string? LastUpdated { get; set; }
}

/// <summary>
/// Where the Privacy / Terms links point, and whether to show them at all. Resolved once at startup: <see cref="Enabled"/> is true only when
/// sign-up is available (<c>MultiUserSettings.SignUpAvailable</c>), so a closed or invite-less install shows no legal links and maps no legal routes.
/// </summary>
internal sealed record LegalLinks(bool Enabled, string PrivacyHref, string TermsHref)
{
    public const string PrivacyPath = "/legal/privacy";
    public const string TermsPath = "/legal/terms";

    internal static LegalLinks Create(bool signUpAvailable, LegalOptions options) =>
        new(signUpAvailable, Resolve(options.PrivacyUrl, PrivacyPath), Resolve(options.TermsUrl, TermsPath));

    /// <summary>An operator URL is used only when it is an absolute http(s) URL (never <c>javascript:</c> or relative); anything else falls back to the built-in page.</summary>
    internal static string Resolve(string? configured, string fallback) =>
        Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : fallback;
}
