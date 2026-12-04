using System.Net;
using System.Text;

namespace FlowLedger.Web.Auth;

/// <summary>
/// The Privacy Policy and Terms of Service pages (#316). The built-in text is a TEMPLATE for the operator to replace, never legal advice, and it
/// says so at the top of the page. Everything operator-supplied is HTML-encoded; no markup is interpreted. When the operator provides
/// <c>Legal:PrivacyText</c> / <c>Legal:TermsText</c> the template (and its warning) is replaced by exactly that text.
/// </summary>
internal static class LegalPages
{
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    /// <summary>A visible, high-contrast placeholder the operator must replace; kept inline so it survives copy and paste into a custom text.</summary>
    private static string Ph(string what) => $"<span class=\"ph\">[OPERATOR: {E(what)}]</span>";

    private static string Name(LegalOptions o) =>
        string.IsNullOrWhiteSpace(o.OperatorName) ? Ph("your organisation's legal name") : E(o.OperatorName.Trim());

    private static string Contact(LegalOptions o) =>
        string.IsNullOrWhiteSpace(o.ContactEmail) ? Ph("a contact address for privacy requests") : E(o.ContactEmail.Trim());

    private static string Banner(string what) =>
        "<div class=\"msg tpl\" role=\"note\"><strong>Template - not legal advice.</strong> This " + E(what) +
        " is placeholder text supplied with the FlowLedger software. The operator of this site has not yet replaced it. " +
        "Highlighted <span class=\"ph\">[OPERATOR: ...]</span> items must be completed or removed, and the whole text should be reviewed by a qualified lawyer " +
        "before real people rely on it.</div>";

    private static string Updated(LegalOptions o) =>
        string.IsNullOrWhiteSpace(o.LastUpdated) ? string.Empty : $"<p>Last updated: {E(o.LastUpdated.Trim())}</p>";

    private static string Paragraphs(string text) =>
        string.Concat(text.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => "<p>" + E(p).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>"));

    private static string Back() => "<p class=\"links\"><a href=\"/\">Back to FlowLedger</a></p>";

    public static string Privacy(LegalOptions o)
    {
        if (!string.IsNullOrWhiteSpace(o.PrivacyText))
        {
            return AccountPages.Document("Privacy Policy", Updated(o) + Paragraphs(o.PrivacyText) + Back(), wide: true);
        }

        var sb = new StringBuilder(Banner("privacy policy")).Append(Updated(o));
        sb.Append("<h2>Who is responsible</h2><p>").Append(Name(o)).Append(" runs this FlowLedger instance. Privacy requests: ").Append(Contact(o)).Append(".</p>");
        sb.Append("<h2>What FlowLedger stores</h2><p>FlowLedger stores what you enter or import (accounts, balances, transactions, budgets, goals, saved reports) and, if you connect ")
            .Append("a bank-linking provider, the account and transaction data that provider returns. It also stores your sign-in details (email address, display name, ")
            .Append("and a password hash if you use a local account). ").Append(Ph("list any other data this operator collects, such as logs or analytics")).Append("</p>");
        sb.Append("<h2>Who it is shared with</h2><p>Bank connections and email delivery involve third-party services. ").Append(Ph("list the providers this operator actually uses, for example a bank-linking provider, an email service, a payment processor, hosting")).Append("</p>");
        sb.Append("<h2>How long it is kept</h2><p>").Append(Ph("state the retention periods this operator applies, including backups and billing records")).Append("</p>");
        sb.Append("<h2>Your choices</h2><p>When you are signed in you can download a copy of your data from <em>Settings, Your data</em> and delete your data from <em>Settings, Linked logins</em>. ")
            .Append(Ph("describe what else happens on deletion (backups, billing records) and how quickly")).Append("</p>");
        sb.Append("<h2>Your rights</h2><p>").Append(Ph("describe the rights that apply where this operator and its users are located, and how to exercise them")).Append("</p>");
        sb.Append("<h2>Changes to this policy</h2><p>").Append(Ph("how users will be told about changes")).Append("</p>");
        sb.Append(Back());
        return AccountPages.Document("Privacy Policy", sb.ToString(), wide: true);
    }

    public static string Terms(LegalOptions o)
    {
        if (!string.IsNullOrWhiteSpace(o.TermsText))
        {
            return AccountPages.Document("Terms of Service", Updated(o) + Paragraphs(o.TermsText) + Back(), wide: true);
        }

        var sb = new StringBuilder(Banner("terms of service")).Append(Updated(o));
        sb.Append("<h2>The service</h2><p>").Append(Name(o)).Append(" provides this FlowLedger instance. ").Append(Ph("describe the service, who may use it, and any age or eligibility limits")).Append("</p>");
        sb.Append("<h2>Your account</h2><p>").Append(Ph("rules for accounts, such as keeping sign-in details secure and one person per account")).Append("</p>");
        sb.Append("<h2>Your data</h2><p>You keep your data. You can download a copy at any time from <em>Settings, Your data</em>. ")
            .Append(Ph("state what happens to data when an account is closed or a subscription ends")).Append("</p>");
        sb.Append("<h2>Not financial advice</h2><p>").Append(Ph("state what FlowLedger's figures, forecasts and tax estimates are and are not, as appropriate where you operate")).Append("</p>");
        sb.Append("<h2>Fees</h2><p>").Append(Ph("describe plans, prices, renewal and refunds, or remove this section if the service is free")).Append("</p>");
        sb.Append("<h2>Availability and liability</h2><p>").Append(Ph("warranty disclaimer and limits of liability, as permitted where you operate")).Append("</p>");
        sb.Append("<h2>Ending the service</h2><p>").Append(Ph("how either side can end the agreement")).Append("</p>");
        sb.Append("<h2>Contact and governing law</h2><p>").Append(Contact(o)).Append(". ").Append(Ph("governing law and where disputes are handled")).Append("</p>");
        sb.Append(Back());
        return AccountPages.Document("Terms of Service", sb.ToString(), wide: true);
    }
}
