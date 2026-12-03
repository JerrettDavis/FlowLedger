using System.Globalization;
using System.Net.Mail;

namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// Format checks on a value before it is stored. Error text names the field and the rule; it never repeats the submitted value (it may be a secret).
/// </summary>
internal static class SetupFieldValidator
{
    public const int MaxLength = 4096;

    /// <summary>Null when the value is acceptable, otherwise what to fix.</summary>
    public static string? Error(SetupField field, string value, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (value.Length > MaxLength)
        {
            return $"{field.Label} is too long (at most {MaxLength.ToString(CultureInfo.InvariantCulture)} characters).";
        }

        // PEM private keys legitimately contain newlines; everything else is a single line without control characters.
        var multiline = field.ConfigKey.EndsWith(":PrivateKey", StringComparison.Ordinal);
        if (value.Any(c => char.IsControl(c) && !(multiline && c is '\n' or '\r')))
        {
            return $"{field.Label} contains a control character (a stray line break from copy and paste?).";
        }

        if (field.Kind == SetupFieldKind.Choice && field.Choices is { } choices && !choices.Contains(value, StringComparer.Ordinal))
        {
            return $"{field.Label} must be one of: {string.Join(", ", choices)}.";
        }

        return field.ConfigKey switch
        {
            "Signup:PublicBaseUrl" => PublicBaseUrlError(value, isDevelopment),
            "Email:Smtp:Port" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
                ? null
                : "The SMTP port must be a number between 1 and 65535.",
            "Email:Smtp:FromAddress" => IsEmail(value) ? null : "The from address must be an email address.",
            "Billing:Stripe:SecretKey" => StripeKeyMode(value) is null
                ? "That is not a Stripe secret or restricted key (sk_test_, sk_live_, rk_test_ or rk_live_). Publishable keys (pk_) do not work here."
                : null,
            "Billing:Stripe:WebhookSecret" => value.StartsWith("whsec_", StringComparison.Ordinal) ? null : "A Stripe webhook signing secret starts with whsec_.",
            "Billing:BasePlan:PriceId" or "Billing:Connectivity:PriceId" =>
                value.StartsWith("price_", StringComparison.Ordinal) ? null : "A Stripe price id starts with price_.",
            "Billing:AddOnPrices" => AddOnPricesError(value),
            "Billing:Stripe:SuccessUrl" or "Billing:Stripe:CancelUrl" or "Billing:Stripe:PortalReturnUrl" =>
                Uri.TryCreate(value, UriKind.Absolute, out var redirect) && redirect.Scheme is "https" or "http" ? null : "Enter an absolute http(s) URL.",
            "SimpleFin:AccessUrl" => Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? null : "The access URL must be an absolute URL.",
            _ => null,
        };
    }

    /// <summary>"test" or "live" for a Stripe secret or restricted key, otherwise null.</summary>
    public static string? StripeKeyMode(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var k = key.Trim();
        if (k.StartsWith("sk_test_", StringComparison.Ordinal) || k.StartsWith("rk_test_", StringComparison.Ordinal))
        {
            return k.Length > 12 ? "test" : null;
        }

        return (k.StartsWith("sk_live_", StringComparison.Ordinal) || k.StartsWith("rk_live_", StringComparison.Ordinal)) && k.Length > 12 ? "live" : null;
    }

    /// <summary>An origin only (scheme, host, optional port), https unless Development.</summary>
    public static string? PublicBaseUrlError(string? value, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return "Enter the full address people use, for example https://flow.example.com.";
        }

        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || value.Trim().EndsWith('/'))
        {
            return "Use the origin only: no path, query or trailing slash.";
        }

        if (uri.Scheme == "http" && !isDevelopment)
        {
            return "Outside Development the public address must be https.";
        }

        return null;
    }

    private static string? AddOnPricesError(string value)
    {
        foreach (var pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || !parts[1].StartsWith("price_", StringComparison.Ordinal))
            {
                return "Add-on prices are comma separated addOnId=price_id pairs.";
            }
        }

        return null;
    }

    private static bool IsEmail(string value) => MailAddress.TryCreate(value, out var address) && address.Address == value;
}
