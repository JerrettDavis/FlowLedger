using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace FlowLedger.Identity;

/// <summary>Answers whether a password appears in a known breach corpus. Behind an interface so tests (and offline installs) never call the network.</summary>
internal interface IBreachedPasswordChecker
{
    Task<bool> IsBreachedAsync(string password, CancellationToken ct = default);
}

/// <summary>Never reports a breach. Used when <c>Signup:BreachCheck=false</c>.</summary>
internal sealed class NoBreachedPasswordChecker : IBreachedPasswordChecker
{
    public Task<bool> IsBreachedAsync(string password, CancellationToken ct = default) => Task.FromResult(false);
}

/// <summary>
/// Have I Been Pwned "Pwned Passwords" range API with k-anonymity: only the first 5 hex characters of the SHA-1 leave the server and the match is
/// made locally. A lookup failure fails open (the password is accepted and a warning logged) so an HIBP outage cannot block sign-up.
/// </summary>
internal sealed partial class HibpBreachedPasswordChecker(HttpClient http, ILogger<HibpBreachedPasswordChecker> logger) : IBreachedPasswordChecker
{
    public const int PrefixLength = 5;

    public async Task<bool> IsBreachedAsync(string password, CancellationToken ct = default)
    {
        var (prefix, suffix) = HashParts(password);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"range/{prefix}", UriKind.Relative));
            request.Headers.TryAddWithoutValidation("Add-Padding", "true");
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            return ContainsSuffix(body, suffix);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogLookupFailed(logger, ex.Message);
            return false;
        }
    }

    internal static (string Prefix, string Suffix) HashParts(string password)
    {
#pragma warning disable CA5350 // SHA-1 is mandated by the Pwned Passwords range API; it is a lookup key, not a security control.
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
#pragma warning restore CA5350
        return (hash[..PrefixLength], hash[PrefixLength..]);
    }

    /// <summary>Lines are <c>SUFFIX:COUNT</c>; padding entries (count 0) added by <c>Add-Padding</c> never count as a match.</summary>
    internal static bool ContainsSuffix(string body, string suffix)
    {
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(':');
            if (parts.Length == 2
                && string.Equals(parts[0], suffix, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The password breach check could not be completed ({Reason}); the password was accepted without it.")]
    private static partial void LogLookupFailed(ILogger logger, string reason);
}

/// <summary>Rejects a password found in a breach corpus at registration and reset.</summary>
internal sealed class BreachedPasswordValidator(IBreachedPasswordChecker checker) : IPasswordValidator<ApplicationUser>
{
    public const string ErrorCode = "PasswordBreached";

    public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        if (string.IsNullOrEmpty(password) || !await checker.IsBreachedAsync(password))
        {
            return IdentityResult.Success;
        }

        return IdentityResult.Failed(new IdentityError
        {
            Code = ErrorCode,
            Description = "That password has appeared in a known data breach. Choose a different one.",
        });
    }
}
