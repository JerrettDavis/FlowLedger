using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace FlowLedger.Identity;

/// <summary>What a pending-second-factor ticket points at.</summary>
internal sealed record PendingMfa(Guid UserId, string Stamp);

/// <summary>
/// The hand-off between "password accepted" and "second factor accepted". The ticket is encrypted and time-limited with the shared data-protection key
/// ring (so it works across instances), is bound to the account's security stamp (a password reset in between voids it) and is NOT a session: it only
/// lets <see cref="LocalAccountService.CompleteMfaAsync"/> ask for a code.
/// </summary>
internal sealed class MfaTicketProtector(IDataProtectionProvider provider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector("FlowLedger.Identity.MfaTicket.v1").ToTimeLimitedDataProtector();

    public string Issue(Guid userId, string stamp) =>
        _protector.Protect(string.Create(CultureInfo.InvariantCulture, $"{userId:D}|{stamp}"), Lifetime);

    /// <summary>The pending sign-in, or null when the ticket is missing, tampered with or expired.</summary>
    public PendingMfa? Redeem(string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 2048)
        {
            return null;
        }

        try
        {
            var plain = _protector.Unprotect(ticket);
            var cut = plain.IndexOf('|', StringComparison.Ordinal);
            return cut > 0 && Guid.TryParse(plain.AsSpan(0, cut), out var id) ? new PendingMfa(id, plain[(cut + 1)..]) : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
