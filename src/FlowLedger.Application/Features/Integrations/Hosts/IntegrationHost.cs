using System.Globalization;
using System.Net;

namespace FlowLedger.Application.Features.Integrations.Hosts;

/// <summary>
/// Normalises a user-supplied plugin URL to the host identity the allowlist is keyed by: <c>https://host[:port]</c>, lowercase ASCII
/// (IDN converted to punycode), no trailing dot, default port elided, path and query dropped. Anything that could make the host the
/// allowlist sees differ from the host the client connects to is refused rather than reinterpreted: userinfo, fragments, backslashes,
/// percent-encoding and whitespace in the URL, and every IP literal spelling (including the decimal, hex and octal IPv4 shorthands).
/// Private names (<c>localhost</c>, single-label, <c>.local</c>, <c>.internal</c>, ...) and plain http are refused too. Non-default ports
/// are refused unless the operator-only <c>allowNonDefaultPorts</c> is set. This is an identity check, not the SSRF guard: the
/// <see cref="IntegrationUrl"/> rules and the pinned-socket address check still apply at connect time.
/// </summary>
internal static class IntegrationHost
{
    public const int MaxLength = 2048;

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true, AllowUnassigned = false };

    /// <summary>Exact names and suffixes that only ever resolve inside a private network.</summary>
    private static readonly string[] PrivateNames = ["localhost", "localdomain"];
    private static readonly string[] PrivateSuffixes = [".localhost", ".local", ".internal", ".localdomain", ".lan", ".home.arpa", ".intranet"];

    public static bool TryNormalize(string? raw, out string? host, out string? error) =>
        TryNormalize(raw, allowNonDefaultPorts: false, out host, out error);

    public static bool TryNormalize(string? raw, bool allowNonDefaultPorts, out string? host, out string? error)
    {
        host = null;
        string? normalized;
        try
        {
            error = Check(raw, allowNonDefaultPorts, out normalized);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            // Tenant-controlled text: any parser refusal is a field error, never an exception out of a Try method.
            error = "The server name is not a valid domain name.";
            return false;
        }

        if (error is not null)
        {
            return false;
        }

        host = normalized;
        return true;
    }

    private static string? Check(string? raw, bool allowNonDefaultPorts, out string? normalized)
    {
        normalized = null;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return "Enter the https address of the server.";
        }

        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "The address must start with https://.";
        }

        // Characters that different URL parsers disagree on are refused, never reinterpreted.
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || text.Contains('\\') || text.Contains('%'))
        {
            return "The address contains characters that are not allowed (spaces, backslashes or percent-encoding).";
        }

        var hostPort = HostPortSegment(text);
        if (hostPort.Contains('@') || text.Contains('#'))
        {
            return "The address must not contain a user name, password or fragment.";
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "Enter a valid https address.";
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || hostPort.StartsWith('['))
        {
            return "Use the server's domain name, not an IP address.";
        }

        if (uri.HostNameType != UriHostNameType.Dns)
        {
            return "Enter a valid https address.";
        }

        var name = AsciiHost(uri);
        if (name is null)
        {
            return "The server name is not a valid domain name.";
        }

        if (IPAddress.TryParse(name, out _) || LooksNumeric(name))
        {
            return "Use the server's domain name, not an IP address.";
        }

        if (!name.Contains('.') || PrivateNames.Contains(name) || PrivateSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal)))
        {
            return "Use the server's public domain name. Local and internal names are not allowed.";
        }

        if (!uri.IsDefaultPort && !allowNonDefaultPorts)
        {
            return "Use the standard https port (443).";
        }

        normalized = uri.IsDefaultPort ? $"https://{name}" : $"https://{name}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
        return null;
    }

    /// <summary>
    /// The raw text between <c>https://</c> and the first <c>/</c>, <c>?</c> or <c>#</c> (host and port, plus any user info the caller then refuses),
    /// before any parser touches it. A plain string slice: it decides nothing by itself.
    /// </summary>
    private static string HostPortSegment(string text)
    {
        var rest = text["https://".Length..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>
    /// Lowercase punycode with one trailing dot removed, or null when a label is empty, too long or not a valid host label. <see cref="Uri.IdnHost"/>
    /// throws for hosts that <see cref="Uri.TryCreate(string?, UriKind, out Uri?)"/> accepted but IDNA rejects (a zero-width joiner, a fullwidth
    /// <c>?</c>, <c>:</c>, <c>/</c> or <c>@</c>); that is a refusal, never an exception out of a Try method.
    /// </summary>
    private static string? AsciiHost(Uri uri)
    {
        try
        {
            var idnHost = uri.IdnHost;
            var name = idnHost.EndsWith('.') ? idnHost[..^1] : idnHost;
            if (name.Length == 0 || name.Length > 253)
            {
                return null;
            }

            // Round-trip through Unicode so an uppercase or otherwise non-canonical punycode spelling collapses to one form.
            var ascii = Idn.GetAscii(Idn.GetUnicode(name.ToLowerInvariant())).ToLowerInvariant();
            return ascii.Split('.').Any(l => l.Length == 0) ? null : ascii;
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A name whose last label is numeric (<c>2130706433</c>, <c>127.1</c>, <c>0x7f.1</c>, <c>0177.0.0.1</c>) is an IPv4 address to WHATWG
    /// parsers and some resolvers, whatever <see cref="Uri"/> made of it. No real top-level domain is numeric, so all of them are refused.
    /// </summary>
    private static bool LooksNumeric(string name)
    {
        var last = name[(name.LastIndexOf('.') + 1)..];
        return last.All(char.IsAsciiDigit)
            || (last.StartsWith("0x", StringComparison.Ordinal) && last[2..].All(char.IsAsciiHexDigit));
    }
}

/// <summary>Where a <c>(plugin, host)</c> pair stands on the allowlist. <see cref="Official"/> comes from the plugin descriptor, never from a row.</summary>
internal enum HostStatus
{
    Official,
    Approved,
    Pending,
    Rejected,
    Revoked
}

internal sealed record HostDecision(
    string PluginId, string Host, HostStatus Status, string? Reason, DateTimeOffset? DecidedAt, HostProbeResult? Probe = null, DateTimeOffset? ProbedAt = null)
{
    /// <summary>Another submission holds an unexpired claim to probe this host and has not recorded its result yet.</summary>
    public bool ProbeInProgress { get; init; }
}
