using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.Persistence;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// Read-only Stripe calls for the wizard: GET /v1/account and GET /v1/prices/{id}. Nothing is created, updated or deleted, and the key travels only in the
/// Authorization header (never a URL, never a log line). Used only when the operator presses Verify; no test and no startup path calls it.
/// </summary>
internal sealed class StripeReadClient(HttpClient http) : IStripeReadClient
{
    public async Task<string> GetAccountIdAsync(string secretKey, CancellationToken ct)
    {
        using var response = await SendAsync(secretKey, "v1/account", ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized)
        {
            throw new SetupProbeException("Stripe rejected the key (invalid, expired or revoked). Copy a fresh secret key from the Stripe dashboard.");
        }

        if (response.StatusCode is HttpStatusCode.Forbidden)
        {
            throw new SetupProbeException("The key is valid but a restricted key without permission to read the account. Grant it read access to Account and Prices, or use the standard secret key.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new SetupProbeException($"Stripe answered HTTP {(int)response.StatusCode}. Try again shortly.");
        }

        using var doc = await ReadAsync(response, ct);
        return doc.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value ? value : "(unknown account)";
    }

    public async Task<StripePriceInfo?> GetPriceAsync(string secretKey, string priceId, CancellationToken ct)
    {
        using var response = await SendAsync(secretKey, "v1/prices/" + Uri.EscapeDataString(priceId), ct);
        if (response.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SetupProbeException("The key may read the account but not prices. Grant a restricted key read access to Prices.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new SetupProbeException($"Stripe answered HTTP {(int)response.StatusCode} for a price lookup. Try again shortly.");
        }

        using var doc = await ReadAsync(response, ct);
        var root = doc.RootElement;
        return new StripePriceInfo(
            priceId,
            root.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True,
            root.TryGetProperty("livemode", out var live) && live.ValueKind == JsonValueKind.True,
            root.TryGetProperty("type", out var type) && string.Equals(type.GetString(), "recurring", StringComparison.Ordinal));
    }

    private async Task<HttpResponseMessage> SendAsync(string secretKey, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secretKey);
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            throw new SetupProbeException("Could not reach Stripe from this server (network, DNS or timeout). Check outbound access to api.stripe.com.", ex);
        }
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            throw new SetupProbeException("Stripe answered with something that is not JSON. Try again shortly.", ex);
        }
    }
}

/// <summary>Connects, negotiates TLS and authenticates against the SMTP server, then disconnects. Sends no mail.</summary>
internal sealed class SmtpProbe : ISmtpProbe
{
    public Task ProbeAsync(SmtpProbeRequest request, CancellationToken ct) => RunAsync(request, (_, _) => Task.CompletedTask, ct);

    /// <summary>Connects (TLS as configured), authenticates when credentials are given, runs <paramref name="work"/>, disconnects. Failures become actionable <see cref="SetupProbeException"/>s that never carry the password.</summary>
    internal static async Task RunAsync(SmtpProbeRequest request, Func<SmtpClient, CancellationToken, Task> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var client = new SmtpClient { Timeout = 15_000 };
        var security = request.Port == 465 ? SecureSocketOptions.SslOnConnect : request.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;
        try
        {
            await client.ConnectAsync(request.Host, request.Port, security, ct);
            if (request.UserName is not null && request.Password is not null)
            {
                await client.AuthenticateAsync(request.UserName, request.Password, ct);
            }

            await work(client, ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (AuthenticationException ex)
        {
            throw new SetupProbeException("The server refused the login. Check the user name and password (some providers need an app password or API key).", ex);
        }
        catch (SslHandshakeException ex)
        {
            throw new SetupProbeException("TLS negotiation failed. Check the port and the STARTTLS setting: 587 uses STARTTLS, 465 uses implicit TLS, and the certificate must be valid.", ex);
        }
        catch (SmtpCommandException ex) when (ex.ErrorCode is SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted)
        {
            var what = ex.ErrorCode switch
            {
                SmtpErrorCode.SenderNotAccepted => "refused the From address (many providers only allow a verified sender or domain: verify it in the provider's dashboard)",
                SmtpErrorCode.RecipientNotAccepted => "refused the recipient (check the address, and that the provider allows sending to it, for example a sandbox may only allow verified recipients)",
                _ => "refused the message",
            };
            throw new SetupProbeException($"The server {what}. SMTP status {((int)ex.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}.", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new SetupProbeException("Could not connect to the SMTP server (host, port, firewall or timeout). Check the host and port, and that this server may connect out to it.", ex);
        }
        catch (Exception ex) when (ex is ProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException or CommandException)
        {
            throw new SetupProbeException("The SMTP server answered unexpectedly. Check that the port speaks SMTP and that the settings match the provider's documentation.", ex);
        }
    }
}

/// <summary>Sends one plain-text test message through the configured server (explicit operator action only).</summary>
internal sealed class SmtpTestSender : ISmtpTestSender
{
    public Task SendAsync(SmtpTestMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var mime = new MimeKit.MimeMessage();
        mime.From.Add(new MimeKit.MailboxAddress(message.FromName ?? string.Empty, message.FromAddress));
        mime.To.Add(MimeKit.MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new MimeKit.TextPart("plain") { Text = message.Body };
        return SmtpProbe.RunAsync(message.Connection, async (client, token) => await client.SendAsync(mime, token), ct);
    }
}

/// <summary>Cloudflare siteverify with a dummy token: a bad secret and a bad token produce different error codes.</summary>
internal sealed class TurnstileProbe(HttpClient http) : ITurnstileProbe
{
    public async Task<bool> SecretAcceptedAsync(string secret, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["secret"] = secret, ["response"] = "flowledger-setup-probe" });
        try
        {
            using var response = await http.PostAsync("turnstile/v0/siteverify", content, ct);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("error-codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
            {
                return !codes.EnumerateArray().Any(c => string.Equals(c.GetString(), "invalid-input-secret", StringComparison.Ordinal)
                                                        || string.Equals(c.GetString(), "missing-input-secret", StringComparison.Ordinal));
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TimeoutException)
        {
            throw new SetupProbeException("Could not reach Cloudflare to check the secret (network, DNS or timeout). Check outbound access to challenges.cloudflare.com.", ex);
        }
    }
}

/// <summary>Reads the ledger connection's own role from the catalog (read-only).</summary>
internal sealed class DatabaseRoleProbe(HostDb host) : IDatabaseProbe
{
    internal sealed record RoleRow(string CurrentUser, bool IsSuperuser, bool BypassRls);

    public async Task<DatabaseRoleInfo> InspectAsync(CancellationToken ct)
    {
        try
        {
            await using var db = host.Create();
            var row = await db.Database.SqlQueryRaw<RoleRow>(
                "SELECT current_user::text AS \"CurrentUser\", r.rolsuper AS \"IsSuperuser\", r.rolbypassrls AS \"BypassRls\" FROM pg_roles r WHERE r.rolname = current_user")
                .FirstAsync(ct);
            return new DatabaseRoleInfo(row.CurrentUser, row.IsSuperuser, row.BypassRls);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SetupProbeException("Could not inspect the database role of the ledger connection. Check ConnectionStrings:flowledger.", ex);
        }
    }
}
