using System.Net.Mail;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace FlowLedger.Identity;

/// <summary>Issuer string for local accounts in the ledger's <c>(issuer, subject)</c> identity mapping. Permanent: changing it orphans every local login.</summary>
internal static class LocalIdentityConstants
{
    public const string Issuer = "flowledger-local";
}

/// <summary>What the Web app needs from a local account to build the signed-in principal. The subject is the random account GUID, never the email.</summary>
/// <param name="SecurityStamp">The account's current security stamp. The Web app stores it in the session cookie and rejects the session once the stamp changes (password reset or change).</param>
internal sealed record LocalIdentity(Guid Subject, string Email, bool EmailVerified, string? DisplayName, string SecurityStamp);

internal enum RegisterOutcome
{
    /// <summary>Always returned for a syntactically valid request with an acceptable password, whether or not the address already has an account (no enumeration).</summary>
    Accepted,
    InvalidEmail,
}

internal sealed record RegisterResult(RegisterOutcome Outcome, IReadOnlyList<string> Errors);

internal enum LoginOutcome
{
    Succeeded,
    InvalidCredentials,
    LockedOut,
    EmailNotConfirmed,

    /// <summary>The password was right and the account has a second factor: <see cref="LoginResult.MfaTicket"/> must be redeemed with a code (<see cref="LocalAccountService.CompleteMfaAsync"/>).</summary>
    MfaRequired,
}

/// <param name="MfaTicket">Set only with <see cref="LoginOutcome.MfaRequired"/>: a short-lived, tamper-proof pointer to the half-signed-in account. It is not a session.</param>
internal sealed record LoginResult(LoginOutcome Outcome, LocalIdentity? Identity, string? MfaTicket = null);

internal enum ResetOutcome
{
    Succeeded,
    InvalidToken,
    InvalidPassword,
}

internal sealed record ResetResult(ResetOutcome Outcome, IReadOnlyList<string> Errors);

/// <summary>Outcome of choosing the first password via the confirmation link. <see cref="Identity"/> is set on success so the Web app can sign the user straight in.</summary>
internal sealed record CompleteResult(ResetOutcome Outcome, IReadOnlyList<string> Errors, LocalIdentity? Identity);

/// <summary>
/// Local email + password accounts: register, confirm email, login with lockout, forgot / reset. It never issues a cookie: the Web app turns a
/// successful <see cref="LocalIdentity"/> into a principal on the shared cookie scheme after resolving the ledger tenant.
/// </summary>
internal sealed partial class LocalAccountService(
    UserManager<ApplicationUser> users,
    IAccountEmailSender email,
    IOptions<SignupOptions> options,
    AccountEmailThrottle throttle,
    MfaTicketProtector tickets)
{
    public const int MaxEmailLength = 254;
    public const int MaxDisplayNameLength = 200;

    /// <summary>
    /// Starts a registration: records the address (no password, ever) and emails a confirmation link. The password is chosen only AFTER the link is
    /// redeemed (<see cref="CompleteRegistrationAsync"/>), so whoever typed the address into this form can never hold a credential for it; an
    /// unconfirmed account has no usable password and cannot sign in. Re-registering an unconfirmed address only resends a link.
    /// </summary>
    public async Task<RegisterResult> RegisterAsync(string? emailAddress, string? displayName, Uri publicBase, CancellationToken ct = default, string? clientIp = null)
    {
        var address = NormalizeEmail(emailAddress);
        if (address is null)
        {
            return new RegisterResult(RegisterOutcome.InvalidEmail, ["Enter a valid email address."]);
        }

        // Invite mode: an address that is not invited gets the same "check your email" answer but nothing is created or sent.
        if (options.Value.Mode == FlowLedger.ServiceDefaults.PublicSignupMode.Invite && !options.Value.IsInvited(address))
        {
            return new RegisterResult(RegisterOutcome.Accepted, []);
        }

        // Blocked (for example disposable-mail) domain: the same quiet answer, nothing created or sent.
        if (options.Value.IsBlockedDomain(address))
        {
            return new RegisterResult(RegisterOutcome.Accepted, []);
        }

        var existing = await users.FindByEmailAsync(address);
        if (existing is not null)
        {
            // Same answer as a new account. An unconfirmed address gets a link again and nothing else changes; a confirmed one gets nothing
            // (its owner can use "forgot password").
            if (!existing.EmailConfirmed)
            {
                await SendConfirmationAsync(existing, publicBase, clientIp, ct);
            }

            return new RegisterResult(RegisterOutcome.Accepted, []);
        }

        var user = new ApplicationUser
        {
            UserName = address,
            Email = address,
            DisplayName = Clean(displayName, MaxDisplayNameLength),
        };
        var created = await users.CreateAsync(user);
        if (!created.Succeeded)
        {
            // A concurrent registration of the same address loses the unique-email race: still the generic answer.
            return created.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName")
                ? new RegisterResult(RegisterOutcome.Accepted, [])
                : new RegisterResult(RegisterOutcome.InvalidEmail, created.Errors.Select(e => e.Description).ToList());
        }

        await SendConfirmationAsync(user, publicBase, clientIp, ct);
        return new RegisterResult(RegisterOutcome.Accepted, []);
    }

    /// <summary>Checks a confirmation link without using it (the page that asks for the password is shown only for a live link).</summary>
    public async Task<bool> IsConfirmationLinkValidAsync(Guid userId, string? token)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        var raw = DecodeToken(token);
        return user is not null && raw is not null && !user.EmailConfirmed && user.PasswordHash is null
            && await users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider, UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, raw);
    }

    /// <summary>
    /// Redeems the confirmation link (proof of mailbox control) and sets the password in one step. The password is validated first, so a weak or breached
    /// one does not burn the link. Only an unconfirmed account with no password can be completed this way.
    /// </summary>
    public async Task<CompleteResult> CompleteRegistrationAsync(Guid userId, string? token, string? password, CancellationToken ct = default)
    {
        var invalid = new CompleteResult(ResetOutcome.InvalidToken, ["This confirmation link is invalid or has expired."], null);
        var user = await users.FindByIdAsync(userId.ToString());
        var raw = DecodeToken(token);
        if (user is null || raw is null || user.EmailConfirmed || user.PasswordHash is not null)
        {
            return invalid;
        }

        if (!await users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider, UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, raw))
        {
            return invalid;
        }

        foreach (var validator in users.PasswordValidators)
        {
            var verdict = await validator.ValidateAsync(users, user, password);
            if (!verdict.Succeeded)
            {
                return new CompleteResult(ResetOutcome.InvalidPassword, verdict.Errors.Select(e => e.Description).ToList(), null);
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            return new CompleteResult(ResetOutcome.InvalidPassword, ["Enter a password."], null);
        }

        ct.ThrowIfCancellationRequested();
        if (!(await users.ConfirmEmailAsync(user, raw)).Succeeded)
        {
            return invalid;
        }

        var added = await users.AddPasswordAsync(user, password);
        if (!added.Succeeded)
        {
            return new CompleteResult(ResetOutcome.InvalidPassword, added.Errors.Select(e => e.Description).ToList(), null);
        }

        return new CompleteResult(ResetOutcome.Succeeded, [],
            new LocalIdentity(user.Id, user.Email!, EmailVerified: true, user.DisplayName, await users.GetSecurityStampAsync(user)));
    }
    public async Task<LoginResult> LoginAsync(string? emailAddress, string? password)
    {
        var address = NormalizeEmail(emailAddress);
        var user = address is null ? null : await users.FindByEmailAsync(address);
        if (user is null || string.IsNullOrEmpty(password))
        {
            return new LoginResult(LoginOutcome.InvalidCredentials, null);
        }

        if (await users.IsLockedOutAsync(user))
        {
            return new LoginResult(LoginOutcome.LockedOut, null);
        }

        if (!await users.CheckPasswordAsync(user, password))
        {
            await users.AccessFailedAsync(user); // counts towards lockout; may lock the account right now
            return await users.IsLockedOutAsync(user)
                ? new LoginResult(LoginOutcome.LockedOut, null)
                : new LoginResult(LoginOutcome.InvalidCredentials, null);
        }

        // Only someone who knows the password learns the account is unconfirmed.
        if (!user.EmailConfirmed)
        {
            return new LoginResult(LoginOutcome.EmailNotConfirmed, null);
        }

        // Enforced from the account's data, not from the Signup:Mfa switches: turning enrolment off must never downgrade an enrolled account.
        // The failure counter is NOT reset here, so a wrong code (counted in CompleteMfaAsync) and a wrong password share one lockout budget.
        if (await users.GetTwoFactorEnabledAsync(user))
        {
            return new LoginResult(LoginOutcome.MfaRequired, null, tickets.Issue(user.Id, await users.GetSecurityStampAsync(user)));
        }

        await users.ResetAccessFailedCountAsync(user);
        return new LoginResult(LoginOutcome.Succeeded, Identify(user, await users.GetSecurityStampAsync(user)));
    }

    /// <summary>
    /// Second step of a sign-in: redeems the ticket from <see cref="LoginAsync"/> with an authenticator code or a one-time recovery code. A wrong code counts
    /// towards the account lockout exactly like a wrong password (a 6 digit code must not be guessable by spreading attempts over many addresses).
    /// </summary>
    public async Task<LoginResult> CompleteMfaAsync(string? ticket, string? code)
    {
        // A dead ticket (expired, tampered, stamp moved on) answers with no ticket: the caller sends the user back to the password step.
        var dead = new LoginResult(LoginOutcome.InvalidCredentials, null);
        if (tickets.Redeem(ticket) is not { } pending
            || await users.FindByIdAsync(pending.UserId.ToString()) is not { } user
            || !string.Equals(pending.Stamp, user.SecurityStamp, StringComparison.Ordinal)
            || !await users.GetTwoFactorEnabledAsync(user))
        {
            return dead;
        }

        // A wrong code hands the same (still valid) ticket back so the user can try again without re-entering the password.
        var failed = new LoginResult(LoginOutcome.InvalidCredentials, null, ticket);
        if (await users.IsLockedOutAsync(user))
        {
            return new LoginResult(LoginOutcome.LockedOut, null);
        }

        if (!await VerifySecondFactorAsync(user, code))
        {
            await users.AccessFailedAsync(user);
            return await users.IsLockedOutAsync(user) ? new LoginResult(LoginOutcome.LockedOut, null) : failed;
        }

        await users.ResetAccessFailedCountAsync(user);
        // A recovery code is consumed (and the stamp may rotate), so the identity carries the stamp as it is NOW.
        return new LoginResult(LoginOutcome.Succeeded, Identify(user, await users.GetSecurityStampAsync(user)));
    }

    private static LocalIdentity Identify(ApplicationUser user, string stamp) =>
        new(user.Id, user.Email!, EmailVerified: true, user.DisplayName, stamp);

    /// <summary>
    /// True while a signed-in local session is still valid: the account exists and its security stamp is unchanged since sign-in. A password
    /// reset or change rotates the stamp, which ends every session issued before it.
    /// </summary>
    public async Task<bool> IsSessionCurrentAsync(Guid userId, string? stamp)
    {
        if (string.IsNullOrEmpty(stamp) || await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return false;
        }

        // Lockout deliberately does not end a live session: anyone who knows an address could otherwise sign its owner out by failing five logins.
        return string.Equals(stamp, user.SecurityStamp, StringComparison.Ordinal);
    }

    /// <summary>Sends a reset link when the address has a confirmed account. Returns nothing, so the response cannot reveal whether it does.</summary>
    public async Task RequestPasswordResetAsync(string? emailAddress, Uri publicBase, CancellationToken ct = default, string? clientIp = null)
    {
        var address = NormalizeEmail(emailAddress);
        var user = address is null ? null : await users.FindByEmailAsync(address);
        if (user is null || !user.EmailConfirmed)
        {
            return;
        }

        // Over the per-address / per-client limit: send nothing and say nothing (the caller's answer is the same).
        if (!await throttle.TryAcquireAsync(user.Email!, clientIp, ct))
        {
            return;
        }

        var token = EncodeToken(await users.GeneratePasswordResetTokenAsync(user));
        await email.SendPasswordResetAsync(user.Id, user.Email!, Link(publicBase, "/auth/reset-password", user.Id, token), ct);
    }

    public async Task<ResetResult> ResetPasswordAsync(Guid userId, string? token, string? newPassword)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        var raw = DecodeToken(token);
        if (user is null || raw is null)
        {
            return new ResetResult(ResetOutcome.InvalidToken, ["This reset link is invalid or has expired."]);
        }

        var result = await users.ResetPasswordAsync(user, raw, newPassword ?? string.Empty);
        if (result.Succeeded)
        {
            await users.SetLockoutEndDateAsync(user, null);
            await users.ResetAccessFailedCountAsync(user);
            return new ResetResult(ResetOutcome.Succeeded, []);
        }

        return result.Errors.Any(e => e.Code == "InvalidToken")
            ? new ResetResult(ResetOutcome.InvalidToken, ["This reset link is invalid or has expired."])
            : new ResetResult(ResetOutcome.InvalidPassword, result.Errors.Select(e => e.Description).ToList());
    }

    /// <summary>
    /// Changes the password of a signed-in local account. The current password is required (a stolen session cannot take the account over), a wrong one
    /// counts towards lockout, the new one goes through the same validators as every password (length, breach check), and the security stamp rotates, which
    /// ends every other session of the account.
    /// </summary>
    public async Task<ResetResult> ChangePasswordAsync(Guid userId, string? currentPassword, string? newPassword)
    {
        var rejected = new ResetResult(ResetOutcome.InvalidPassword, ["The current password is incorrect."]);
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.PasswordHash is null || string.IsNullOrEmpty(currentPassword))
        {
            return rejected;
        }

        if (await users.IsLockedOutAsync(user))
        {
            return new ResetResult(ResetOutcome.InvalidPassword, ["Too many failed attempts. Try again in 15 minutes, or reset your password."]);
        }

        if (string.IsNullOrEmpty(newPassword))
        {
            return new ResetResult(ResetOutcome.InvalidPassword, ["Enter a new password."]);
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            return new ResetResult(ResetOutcome.InvalidPassword, ["Choose a password different from the current one."]);
        }

        var result = await users.ChangePasswordAsync(user, currentPassword, newPassword);
        if (result.Succeeded)
        {
            await users.ResetAccessFailedCountAsync(user);
            return new ResetResult(ResetOutcome.Succeeded, []);
        }

        if (result.Errors.Any(e => e.Code == "PasswordMismatch"))
        {
            await users.AccessFailedAsync(user);
            return rejected;
        }

        return new ResetResult(ResetOutcome.InvalidPassword, result.Errors.Select(e => e.Description).ToList());
    }

    private async Task SendConfirmationAsync(ApplicationUser user, Uri publicBase, string? clientIp, CancellationToken ct)
    {
        if (!await throttle.TryAcquireAsync(user.Email!, clientIp, ct))
        {
            return;
        }

        var token = EncodeToken(await users.GenerateEmailConfirmationTokenAsync(user));
        await email.SendConfirmationAsync(user.Id, user.Email!, Link(publicBase, "/auth/confirm-email", user.Id, token), ct);
    }

    internal static Uri Link(Uri publicBase, string path, Guid userId, string token) =>
        new(publicBase, $"{path}?uid={userId:D}&token={Uri.EscapeDataString(token)}");

    internal static string EncodeToken(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    internal static string? DecodeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Trimmed, bounded, syntactically valid address, or null.</summary>
    internal static string? NormalizeEmail(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxEmailLength || !MailAddress.TryCreate(trimmed, out var parsed) || parsed.Address != trimmed)
        {
            return null;
        }

        return trimmed;
    }

    private static string? Clean(string? value, int max)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var clean = new string(trimmed.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length > max ? clean[..max] : clean;
    }
}
