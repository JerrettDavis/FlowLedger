using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlowLedger.Application.Features.Setup;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// TXT lookups for the DNS check over DNS-over-HTTPS (the JSON API Cloudflare and Google both serve), so the wizard needs no DNS library and no raw
/// UDP from the container. Only the record names the operator is checking leave the server (the From domain, <c>_dmarc.</c> and <c>_domainkey.</c> names), only
/// when they press the button. The resolver is <c>Setup:Dns:DohUrl</c> (default Cloudflare).
/// </summary>
internal sealed partial class DohTxtResolver(HttpClient http) : IDnsTxtResolver
{
    private const int NoError = 0;
    private const int NameError = 3;
    private const int TxtType = 16;

    [GeneratedRegex(@"""(?<part>(?:[^""\\]|\\.)*)""", RegexOptions.ExplicitCapture, 200)]
    private static partial Regex QuotedPart();

    public async Task<IReadOnlyList<string>> LookupTxtAsync(string name, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"?name={Uri.EscapeDataString(name)}&type=TXT");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new SetupProbeException($"The DNS resolver answered HTTP {(int)response.StatusCode}. Try again shortly.");
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;
            var status = root.TryGetProperty("Status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : -1;
            if (status == NameError)
            {
                return [];
            }

            if (status != NoError)
            {
                throw new SetupProbeException($"The DNS resolver could not answer for {name} (status {status.ToString(System.Globalization.CultureInfo.InvariantCulture)}). Try again shortly.");
            }

            if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return [.. answers.EnumerateArray()
                .Where(a => a.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.GetInt32() == TxtType)
                .Select(a => Join(a.TryGetProperty("data", out var d) ? d.GetString() ?? string.Empty : string.Empty))];
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException) && !ct.IsCancellationRequested)
        {
            throw new SetupProbeException("Could not reach the DNS resolver from this server (network, DNS or timeout). Check outbound HTTPS access, or set Setup__Dns__DohUrl to a resolver you can reach.", ex);
        }
    }

    /// <summary>A TXT answer is one or more quoted strings (<c>"v=spf1 " "include:x ~all"</c>): the record is their concatenation.</summary>
    internal static string Join(string data)
    {
        var matches = QuotedPart().Matches(data);
        if (matches.Count == 0)
        {
            return data.Trim();
        }

        var sb = new StringBuilder();
        foreach (Match m in matches)
        {
            sb.Append(m.Groups["part"].Value.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal));
        }

        return sb.ToString();
    }
}
