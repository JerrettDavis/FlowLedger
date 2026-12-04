using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Identity;

/// <summary>What a passkey ceremony hands the browser: the WebAuthn options as JSON, and the protected state the server needs to finish it.</summary>
internal sealed record PasskeyChallenge(string OptionsJson, string ProtectedState);

internal sealed record PasskeyView(string Id, string Name, DateTimeOffset CreatedAt);

internal enum PasskeyOutcome
{
    Succeeded,
    InvalidPassword,
    LockedOut,
    Failed,
}

/// <summary>
/// WebAuthn passkeys for local accounts, on top of ASP.NET Core Identity's <see cref="IPasskeyHandler{TUser}"/> (which does the cryptographic verification).
/// Challenge state never touches a cookie scheme: it is data-protected, time-limited, and for registration bound to the signed-in account, so a challenge
/// cannot be replayed from another session. The relying party and allowed origin come from <c>Signup:PublicBaseUrl</c> (see <see cref="IdentityRegistration"/>).
/// A passkey is created with user verification required, so signing in with one stands in for password + second factor.
/// </summary>
internal sealed class LocalPasskeyService(
    UserManager<ApplicationUser> users,
    IdentityStoreDbContext db,
    IPasskeyHandler<ApplicationUser> handler,
    IDataProtectionProvider protection)
{
    public const int MaxNameLength = 80;
    public const int MaxPasskeysPerAccount = 20;
    public static readonly TimeSpan CeremonyLifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _state = protection.CreateProtector("FlowLedger.Identity.PasskeyState.v1").ToTimeLimitedDataProtector();

    // ---- sign in (no session yet) -------------------------------------------------------------------------------------------------------------------

    public async Task<PasskeyChallenge> BeginLoginAsync(HttpContext http)
    {
        var options = await handler.MakeRequestOptionsAsync(user: null, http); // discoverable credentials: the passkey names the account
        return new PasskeyChallenge(options.RequestOptionsJson, Seal("login", Guid.Empty, options.AssertionState));
    }

    /// <summary>The verified account, or null for anything wrong (bad signature, unknown or foreign credential, unconfirmed or locked account, expired challenge).</summary>
    public async Task<LocalIdentity?> CompleteLoginAsync(HttpContext http, string? credentialJson, string? protectedState)
    {
        if (string.IsNullOrWhiteSpace(credentialJson) || Open(protectedState, "login") is not { } state)
        {
            return null;
        }

        var result = await handler.PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = http, CredentialJson = credentialJson, AssertionState = state.State });
        if (!result.Succeeded)
        {
            return null;
        }

        var user = result.User;
        if (!user.EmailConfirmed || await users.IsLockedOutAsync(user))
        {
            return null;
        }

        if (!(await users.AddOrUpdatePasskeyAsync(user, result.Passkey)).Succeeded) // keeps the signature counter current
        {
            return null;
        }

        return new LocalIdentity(user.Id, user.Email!, EmailVerified: true, user.DisplayName, await users.GetSecurityStampAsync(user));
    }

    // ---- manage (signed-in local account) -----------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<PasskeyView>> ListAsync(Guid userId)
    {
        // Whole entities, mapped here: a projection through the store's mapper does not survive every provider (the in-memory one used by tests).
        var rows = await db.UserPasskeys.Where(p => p.UserId == userId).ToListAsync();
        return [.. rows.OrderBy(p => p.Data.CreatedAt)
            .Select(p => new PasskeyView(WebEncoders.Base64UrlEncode(p.CredentialId), string.IsNullOrWhiteSpace(p.Data.Name) ? "Passkey" : p.Data.Name, p.Data.CreatedAt))];
    }

    /// <summary>Starts adding a passkey. Needs the current password: a stolen session must not be able to plant a credential that outlives it.</summary>
    public async Task<(PasskeyOutcome Outcome, PasskeyChallenge? Challenge)> BeginRegistrationAsync(HttpContext http, Guid userId, string? password)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return (PasskeyOutcome.Failed, null);
        }

        if (await CheckPasswordCountingAsync(user, password) is { } refused)
        {
            return (refused, null);
        }

        if (await db.UserPasskeys.CountAsync(p => p.UserId == userId) >= MaxPasskeysPerAccount)
        {
            return (PasskeyOutcome.Failed, null);
        }

        var entity = new PasskeyUserEntity
        {
            Id = user.Id.ToString("D", CultureInfo.InvariantCulture),
            Name = user.Email!,
            DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email! : user.DisplayName,
        };
        var options = await handler.MakeCreationOptionsAsync(entity, http);
        return (PasskeyOutcome.Succeeded, new PasskeyChallenge(options.CreationOptionsJson, Seal("register", userId, options.AttestationState)));
    }

    public async Task<PasskeyOutcome> CompleteRegistrationAsync(HttpContext http, Guid userId, string? credentialJson, string? name, string? protectedState)
    {
        if (string.IsNullOrWhiteSpace(credentialJson) || Open(protectedState, "register") is not { } state || state.UserId != userId
            || await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return PasskeyOutcome.Failed;
        }

        var result = await handler.PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = http, CredentialJson = credentialJson, AttestationState = state.State });
        if (!result.Succeeded || !string.Equals(result.UserEntity.Id, user.Id.ToString("D", CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return PasskeyOutcome.Failed;
        }

        var clean = Clean(name);
        result.Passkey.Name = string.IsNullOrEmpty(clean) ? "Passkey" : clean;
        return (await users.AddOrUpdatePasskeyAsync(user, result.Passkey)).Succeeded ? PasskeyOutcome.Succeeded : PasskeyOutcome.Failed;
    }

    public async Task<PasskeyOutcome> RemoveAsync(Guid userId, string? credentialId, string? password)
    {
        if (await users.FindByIdAsync(userId.ToString()) is not { } user)
        {
            return PasskeyOutcome.Failed;
        }

        if (await CheckPasswordCountingAsync(user, password) is { } refused)
        {
            return refused;
        }

        byte[] id;
        try
        {
            id = WebEncoders.Base64UrlDecode(credentialId ?? string.Empty);
        }
        catch (FormatException)
        {
            return PasskeyOutcome.Failed;
        }

        return (await users.RemovePasskeyAsync(user, id)).Succeeded ? PasskeyOutcome.Succeeded : PasskeyOutcome.Failed;
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------------------------

    private async Task<PasskeyOutcome?> CheckPasswordCountingAsync(ApplicationUser user, string? password)
    {
        if (await users.IsLockedOutAsync(user))
        {
            return PasskeyOutcome.LockedOut;
        }

        if (string.IsNullOrEmpty(password) || !await users.CheckPasswordAsync(user, password))
        {
            await users.AccessFailedAsync(user);
            return PasskeyOutcome.InvalidPassword;
        }

        return null;
    }

    private sealed record Sealed(string Kind, Guid UserId, string? State);

    private string Seal(string kind, Guid userId, string? state) =>
        _state.Protect(System.Text.Json.JsonSerializer.Serialize(new Sealed(kind, userId, state)), CeremonyLifetime);

    private Sealed? Open(string? protectedState, string kind)
    {
        if (string.IsNullOrWhiteSpace(protectedState) || protectedState.Length > 8192)
        {
            return null;
        }

        try
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<Sealed>(_state.Unprotect(protectedState));
            return s is not null && string.Equals(s.Kind, kind, StringComparison.Ordinal) ? s : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string Clean(string? value)
    {
        var trimmed = new string((value ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength] : trimmed;
    }
}
