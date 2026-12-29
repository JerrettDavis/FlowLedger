using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace FlowLedger.Identity;

/// <summary>What the security page shows.</summary>
internal sealed record MfaStatus(bool TotpEnabled, int RecoveryCodesLeft);

/// <summary>The secret to show during enrolment. <see cref="SecurityStamp"/> is the stamp NOW (creating the key may have rotated it), so the Web app can re-issue the session.</summary>
internal sealed record TotpSetup(string SharedKey, Uri OtpAuthUri, string SecurityStamp);

internal enum MfaChangeOutcome
{
    Succeeded,
    InvalidPassword,
    InvalidCode,
    LockedOut,
    NotAvailable,
}

/// <param name="Outcome">What happened.</param>
/// <param name="RecoveryCodes">Shown once, on enabling. Empty otherwise.</param>
/// <param name="SecurityStamp">The stamp after the change (enabling and disabling rotate it); the Web app re-issues the current session with it so only OTHER sessions end.</param>
internal sealed record MfaChangeResult(MfaChangeOutcome Outcome, IReadOnlyList<string> RecoveryCodes, string? SecurityStamp);

/// <summary>TOTP second factor (RFC 6238) on top of ASP.NET Core Identity's authenticator-key and recovery-code storage (both live in the existing <c>user_tokens</c> table).</summary>
internal sealed partial class LocalAccountService
{
    public const int RecoveryCodeCount = 10;

    public async Task<MfaStatus?> GetMfaStatusAsync(Guid userId)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return null;
        }

        var enabled = await users.GetTwoFactorEnabledAsync(user);
        return new MfaStatus(enabled, enabled ? await users.CountRecoveryCodesAsync(user) : 0);
    }

    /// <summary>Creates (once) and returns the authenticator secret for an account that has not enabled TOTP yet. Null when it is already enabled.</summary>
    public async Task<TotpSetup?> BeginTotpSetupAsync(Guid userId)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user || await users.GetTwoFactorEnabledAsync(user))
        {
            return null;
        }

        var key = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            await users.ResetAuthenticatorKeyAsync(user);
            key = await users.GetAuthenticatorKeyAsync(user);
        }

        return new TotpSetup(FormatKey(key!), BuildOtpAuthUri(options.Value.Mfa.Issuer, user.Email!, key!), await users.GetSecurityStampAsync(user));
    }

    /// <summary>
    /// Turns TOTP on after the user proves both things: the current password (a stolen session cannot lock the owner out with its own authenticator) and a
    /// valid code from the new authenticator. Returns the one-time recovery codes.
    /// </summary>
    public async Task<MfaChangeResult> EnableTotpAsync(Guid userId, string? password, string? code)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user || await users.GetTwoFactorEnabledAsync(user)
            || string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)))
        {
            return new MfaChangeResult(MfaChangeOutcome.NotAvailable, [], null);
        }

        if (await CheckPasswordCountingAsync(user, password) is { } refused)
        {
            return refused;
        }

        if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, Digits(code)))
        {
            await users.AccessFailedAsync(user);
            return new MfaChangeResult(MfaChangeOutcome.InvalidCode, [], null);
        }

        await users.ResetAccessFailedCountAsync(user);
        await users.SetTwoFactorEnabledAsync(user, true);
        var codes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount) ?? [];
        return new MfaChangeResult(MfaChangeOutcome.Succeeded, codes.ToList(), await users.GetSecurityStampAsync(user));
    }

    /// <summary>Turns TOTP off. Needs the password AND a current code (or a recovery code); the secret is discarded so it can never be reused.</summary>
    public async Task<MfaChangeResult> DisableTotpAsync(Guid userId, string? password, string? code)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user || !await users.GetTwoFactorEnabledAsync(user))
        {
            return new MfaChangeResult(MfaChangeOutcome.NotAvailable, [], null);
        }

        if (await CheckPasswordCountingAsync(user, password) is { } refused)
        {
            return refused;
        }

        if (!await VerifySecondFactorAsync(user, code))
        {
            await users.AccessFailedAsync(user);
            return new MfaChangeResult(MfaChangeOutcome.InvalidCode, [], null);
        }

        await users.ResetAccessFailedCountAsync(user);
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.ResetAuthenticatorKeyAsync(user);
        return new MfaChangeResult(MfaChangeOutcome.Succeeded, [], await users.GetSecurityStampAsync(user));
    }

    /// <summary>
    /// Re-authentication gate for destructive account actions (#316 account deletion): the current password, plus a current authenticator or recovery
    /// code when TOTP is on. Wrong answers count towards the same lockout as sign-in. Changes nothing on success (no stamp rotation).
    /// <see cref="MfaChangeOutcome.NotAvailable"/> when there is no local account (an external-provider login has no password to confirm).
    /// </summary>
    public async Task<MfaChangeResult> ReauthenticateAsync(Guid userId, string? password, string? code)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return new MfaChangeResult(MfaChangeOutcome.NotAvailable, [], null);
        }

        if (await CheckPasswordCountingAsync(user, password) is { } refused)
        {
            return refused;
        }

        if (await users.GetTwoFactorEnabledAsync(user) && !await VerifySecondFactorAsync(user, code))
        {
            await users.AccessFailedAsync(user);
            return new MfaChangeResult(MfaChangeOutcome.InvalidCode, [], null);
        }

        // Fail closed: if the counter could not be written (concurrent update), the answer is a refusal, not a pass.
        return (await users.ResetAccessFailedCountAsync(user)).Succeeded
            ? new MfaChangeResult(MfaChangeOutcome.Succeeded, [], null)
            : new MfaChangeResult(MfaChangeOutcome.NotAvailable, [], null);
    }

    /// <summary>Null when the password is right; otherwise the refusal (a wrong password counts towards lockout).</summary>
    private async Task<MfaChangeResult?> CheckPasswordCountingAsync(ApplicationUser user, string? password)
    {
        if (await users.IsLockedOutAsync(user))
        {
            return new MfaChangeResult(MfaChangeOutcome.LockedOut, [], null);
        }

        if (string.IsNullOrEmpty(password) || !await users.CheckPasswordAsync(user, password))
        {
            await users.AccessFailedAsync(user);
            return new MfaChangeResult(MfaChangeOutcome.InvalidPassword, [], null);
        }

        return null;
    }

    /// <summary>An authenticator code (6 digits, spaces allowed) or a recovery code (single use, consumed by this call).</summary>
    private async Task<bool> VerifySecondFactorAsync(ApplicationUser user, string? code)
    {
        var digits = Digits(code);

        // Only a code made of digits (and spacing) is an authenticator code. A recovery code can contain exactly six
        // digit characters among its letters, and must not be mistaken for one.
        if (digits.Length == 6 && (code ?? string.Empty).All(c => char.IsAsciiDigit(c) || char.IsWhiteSpace(c)))
        {
            return await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, digits);
        }

        var recovery = code?.Trim();
        return !string.IsNullOrEmpty(recovery) && recovery.Length <= 64
            && (await users.RedeemTwoFactorRecoveryCodeAsync(user, recovery)).Succeeded;
    }

    private static string Digits(string? code) => new((code ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

    /// <summary>The key in groups of four, which is how authenticator apps display it for manual entry.</summary>
    internal static string FormatKey(string key)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < key.Length; i += 4)
        {
            sb.Append(key.AsSpan(i, Math.Min(4, key.Length - i))).Append(' ');
        }

        return sb.ToString().TrimEnd().ToLowerInvariant();
    }

    internal static Uri BuildOtpAuthUri(string issuer, string email, string key) =>
        new(string.Create(CultureInfo.InvariantCulture,
            $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(email)}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&digits=6"));
}
