using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowLedger.Identity;

/// <summary>Limits on how many account emails one address (or one client for one address) can trigger: stops the form being used to mail-bomb a third party.</summary>
internal sealed class EmailThrottleOptions
{
    /// <summary>Confirmation + reset emails per recipient address per hour, from any client. 0 disables the limit.</summary>
    public int PerAddressPerHour { get; set; } = 5;

    /// <summary>Emails per (client IP, recipient address) pair per hour. Lower than the per-address limit, so one client cannot use it all up. 0 disables the limit.</summary>
    public int PerIpAddressPerHour { get; set; } = 3;
}

/// <summary>CAPTCHA settings (section <c>Signup:Captcha</c>). <c>Provider</c> defaults to none; <c>turnstile</c> is Cloudflare Turnstile.</summary>
internal sealed class CaptchaOptions
{
    public const string None = "none";
    public const string Turnstile = "turnstile";

    public string Provider { get; set; } = None;

    /// <summary>The public site key rendered into the page.</summary>
    public string? SiteKey { get; set; }

    public string? SecretKey { get; set; }

    /// <summary>Path of a file holding the secret key (mounted secret). Read once at startup.</summary>
    public string? SecretKeyFile { get; set; }

    public bool IsTurnstile => string.Equals(Provider, Turnstile, StringComparison.OrdinalIgnoreCase);

    public bool Enabled => IsTurnstile;

    /// <summary>Also ask for the CAPTCHA on the sign-in form (default off, so enabling Turnstile for sign-up does not change sign-in). Needs a provider; ignored without one.</summary>
    public bool OnLogin { get; set; }

    public bool EnabledOnSignIn => Enabled && OnLogin;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var provider = Provider?.Trim() ?? string.Empty;
        if (provider.Length > 0 && !string.Equals(provider, None, StringComparison.OrdinalIgnoreCase) && !IsTurnstile)
        {
            errors.Add($"Signup:Captcha:Provider '{provider}' is not supported (use '{None}' or '{Turnstile}').");
            return errors;
        }

        if (!IsTurnstile)
        {
            return errors;
        }

        if (string.IsNullOrWhiteSpace(SiteKey))
        {
            errors.Add("Signup:Captcha:SiteKey is required for Turnstile.");
        }

        if (!string.IsNullOrEmpty(SecretKey) && !string.IsNullOrEmpty(SecretKeyFile))
        {
            errors.Add("Set only one of Signup:Captcha:SecretKey and SecretKeyFile.");
        }
        else if (string.IsNullOrEmpty(SecretKey) && (string.IsNullOrEmpty(SecretKeyFile) || !File.Exists(SecretKeyFile)))
        {
            errors.Add("Signup:Captcha:SecretKey (or an existing SecretKeyFile) is required for Turnstile.");
        }

        return errors;
    }

    public void ResolveSecrets()
    {
        if (!string.IsNullOrEmpty(SecretKeyFile))
        {
            SecretKey = File.ReadAllText(SecretKeyFile).Trim();
        }
    }
}

/// <summary>Checks the human-verification token a form posted. Implementations fail closed: any doubt is "not verified".</summary>
internal interface ICaptchaVerifier
{
    Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct = default);
}

/// <summary>Used when <c>Signup:Captcha:Provider</c> is none: nothing is asked of the visitor.</summary>
internal sealed class NoCaptchaVerifier : ICaptchaVerifier
{
    public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct = default) => Task.FromResult(true);
}

/// <summary>Cloudflare Turnstile server-side verification (siteverify). A network error or a malformed answer counts as failed.</summary>
internal sealed partial class TurnstileCaptchaVerifier(HttpClient http, IOptions<SignupOptions> options, ILogger<TurnstileCaptchaVerifier> logger) : ICaptchaVerifier
{
    public const string Endpoint = "turnstile/v0/siteverify";
    public const int MaxTokenLength = 2048;

    public async Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("secret", options.Value.Captcha.SecretKey ?? string.Empty),
            new("response", token),
        };
        if (!string.IsNullOrEmpty(remoteIp))
        {
            form.Add(new("remoteip", remoteIp));
        }

        try
        {
            using var response = await http.PostAsync(new Uri(Endpoint, UriKind.Relative), new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode)
            {
                LogUnavailable(logger, (int)response.StatusCode);
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            LogFailed(logger, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Turnstile verification answered HTTP {Status}; treating the visitor as unverified.")]
    private static partial void LogUnavailable(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Turnstile verification failed ({ErrorType}); treating the visitor as unverified.")]
    private static partial void LogFailed(ILogger logger, string errorType);
}

/// <summary>
/// Sliding one-hour window of account emails per recipient address and per (client IP, address) pair. State is in memory (per instance) and keyed by a
/// hash, so neither addresses nor IPs are kept. Time comes from <see cref="TimeProvider"/>, so tests move the clock instead of sleeping.
/// </summary>
internal sealed partial class AccountEmailThrottle(IOptions<SignupOptions> options, TimeProvider clock, ILogger<AccountEmailThrottle> logger)
{
    internal static readonly TimeSpan Window = TimeSpan.FromHours(1);
    private const int MaxKeys = 100_000;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private DateTimeOffset _nextSweep;

    /// <summary>True when an email to <paramref name="email"/> may be sent now (and counts it); false when a limit is reached (nothing is counted).</summary>
    public bool TryAcquire(string email, string? clientIp)
    {
        var limits = options.Value.Throttle;
        var now = clock.GetUtcNow();
        var address = "a:" + Hash(email.Trim().ToLowerInvariant());
        var pair = "p:" + Hash((clientIp ?? "unknown") + "|" + email.Trim().ToLowerInvariant());

        lock (_gate)
        {
            if (now >= _nextSweep)
            {
                Sweep(now);
                _nextSweep = now + SweepEvery;
            }

            var perAddress = limits.PerAddressPerHour;
            var perPair = limits.PerIpAddressPerHour;
            if ((perAddress > 0 && Count(address, now) >= perAddress) || (perPair > 0 && Count(pair, now) >= perPair))
            {
                LogThrottled(logger);
                return false;
            }

            if ((perAddress > 0 || perPair > 0) && _hits.Count >= MaxKeys)
            {
                LogSaturated(logger);
                return false; // fail closed: better to withhold a mail than to let a flood of fresh addresses through
            }

            if (perAddress > 0)
            {
                Record(address, now);
            }

            if (perPair > 0)
            {
                Record(pair, now);
            }

            return true;
        }
    }

    private int Count(string key, DateTimeOffset now)
    {
        if (!_hits.TryGetValue(key, out var queue))
        {
            return 0;
        }

        while (queue.Count > 0 && now - queue.Peek() >= Window)
        {
            queue.Dequeue();
        }

        if (queue.Count == 0)
        {
            _hits.Remove(key);
        }

        return queue.Count;
    }

    private void Record(string key, DateTimeOffset now)
    {
        if (!_hits.TryGetValue(key, out var queue))
        {
            _hits[key] = queue = new Queue<DateTimeOffset>();
        }

        queue.Enqueue(now);
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var key in _hits.Keys.ToList())
        {
            _ = Count(key, now);
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [LoggerMessage(Level = LogLevel.Information, Message = "An account email was suppressed by the send throttle (the visitor still saw the normal answer).")]
    private static partial void LogThrottled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The account email throttle table is full; withholding emails until entries expire.")]
    private static partial void LogSaturated(ILogger logger);
}
