using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// Turns the wizard's <c>id=price_id</c> pairs into configuration keys by the entry's position in <c>Billing:AddOns</c> (an add-on id) or
/// <c>Billing:Packages</c> (a package id). An id in both lists is read as the add-on.
/// </summary>
internal static class SetupAddOnPrices
{
    public static IEnumerable<KeyValuePair<string, string?>> Expand(IReadOnlyList<string?> addOnIds, string? pairs, IReadOnlyList<string?>? packageIds = null)
    {
        foreach (var pair in (pairs ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
            {
                continue;
            }

            var index = addOnIds.ToList().FindIndex(id => string.Equals(id, parts[0], StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                yield return new KeyValuePair<string, string?>($"Billing:AddOns:{index.ToString(CultureInfo.InvariantCulture)}:PriceId", parts[1]);
                continue;
            }

            index = (packageIds ?? []).ToList().FindIndex(id => string.Equals(id, parts[0], StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                yield return new KeyValuePair<string, string?>($"Billing:Packages:{index.ToString(CultureInfo.InvariantCulture)}:PriceId", parts[1]);
            }
        }
    }
}

/// <summary>Helpers shared by the key generator and the keys verifier.</summary>
internal static class SetupKeys
{
    /// <summary>A short, non-secret fingerprint (first 4 bytes of SHA-256, hex) that lets the operator and the verifier agree it is the same key without showing it.</summary>
    public static string KeyId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 4).ToLowerInvariant();

    public static string Generate(KeyShape shape)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return shape == KeyShape.Hex32 ? Convert.ToHexString(bytes).ToLowerInvariant() : Convert.ToBase64String(bytes);
    }

    public static bool IsBase64Bytes32(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(value.Trim()).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Checks the public base URL: absolute, an origin only, https outside Development.</summary>
internal sealed class PublicBaseUrlVerifier(ISetupHost host) : ISetupVerifier
{
    public string Id => SetupRegistry.PublicBaseUrl;

    public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var error = SetupFieldValidator.PublicBaseUrlError(context.Get("url"), host.IsDevelopment);
        return Task.FromResult(error is null
            ? new SetupVerifyResult(true, "The public address is a valid origin. Make sure it resolves to this installation.")
            : new SetupVerifyResult(false, error));
    }
}

/// <summary>Connects to the SMTP server, negotiates TLS and authenticates. Sends no mail.</summary>
internal sealed class SmtpSetupVerifier(ISmtpProbe probe) : ISetupVerifier
{
    public string Id => SetupRegistry.Smtp;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var host = context.Get("host")!;
        var port = int.TryParse(context.Get("port"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 587;
        var startTls = !string.Equals(context.Get("starttls"), "false", StringComparison.OrdinalIgnoreCase);
        var user = context.Get("username");
        var password = context.Get("password");

        if (!startTls && port != 465 && (user is not null || password is not null))
        {
            return new SetupVerifyResult(false, "Credentials without STARTTLS would travel in clear text. Turn STARTTLS on, or use port 465 (implicit TLS).");
        }

        if (user is not null && password is null)
        {
            return new SetupVerifyResult(false, "A user name is set but no password. Set the password, or clear the user name for a relay that needs no login.");
        }

        try
        {
            await probe.ProbeAsync(new SmtpProbeRequest(host, port, startTls, user, password), ct);
        }
        catch (SetupProbeException ex)
        {
            return new SetupVerifyResult(false, ex.Message);
        }

        return new SetupVerifyResult(true, $"Connected to {host}:{port.ToString(CultureInfo.InvariantCulture)}" + (user is null ? " (no login)." : " and signed in.") + " No mail was sent.");
    }
}

/// <summary>Asks Cloudflare whether the secret key is a real Turnstile secret.</summary>
internal sealed class TurnstileSetupVerifier(ITurnstileProbe probe) : ISetupVerifier
{
    public string Id => SetupRegistry.Turnstile;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return await probe.SecretAcceptedAsync(context.Get("secret")!, ct)
                ? new SetupVerifyResult(true, "Cloudflare recognised the secret key.")
                : new SetupVerifyResult(false, "Cloudflare rejected the secret key. Copy it again from the Turnstile widget (not the site key).");
        }
        catch (SetupProbeException ex)
        {
            return new SetupVerifyResult(false, ex.Message);
        }
    }
}

/// <summary>
/// Stripe: key shape and mode, then read-only retrieval of the account and every price id. A live key is refused (without calling Stripe) until the
/// operator confirmed live mode on this step.
/// </summary>
internal sealed class StripeSetupVerifier(IStripeReadClient stripe) : ISetupVerifier
{
    public string Id => SetupRegistry.Stripe;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = context.Get("secret-key")!;
        var mode = SetupFieldValidator.StripeKeyMode(key);
        if (mode is null)
        {
            return new SetupVerifyResult(false, "The key is not a Stripe secret or restricted key (it should start with sk_test_, sk_live_, rk_test_ or rk_live_).");
        }

        if (mode == "live" && !context.LiveConfirmed)
        {
            return new SetupVerifyResult(false, "This is a live-mode key and live mode has not been confirmed. Use a test-mode key, or confirm live mode on this step first.", mode);
        }

        var prices = new List<(string Label, string Id)>();
        AddPrice(prices, "base plan", context.Get("price-base"));
        AddPrice(prices, "connectivity", context.Get("price-connectivity"));
        foreach (var pair in (context.Get("price-addons") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            AddPrice(prices, "add-on " + parts[0], parts.Length == 2 ? parts[1] : parts[0]);
        }

        try
        {
            var account = await stripe.GetAccountIdAsync(key, ct);
            foreach (var (label, id) in prices)
            {
                var price = await stripe.GetPriceAsync(key, id, ct);
                if (price is null)
                {
                    return new SetupVerifyResult(false, $"The {label} price {id} was not found in {mode} mode for this account. Check the id and that it was created in {mode} mode.", mode);
                }

                if (!price.Active)
                {
                    return new SetupVerifyResult(false, $"The {label} price {id} is archived in Stripe. Use an active price.", mode);
                }

                if (price.LiveMode != (mode == "live"))
                {
                    return new SetupVerifyResult(false, $"The {label} price {id} belongs to {(price.LiveMode ? "live" : "test")} mode but the key is a {mode}-mode key.", mode);
                }

                if (!price.Recurring)
                {
                    return new SetupVerifyResult(false, $"The {label} price {id} is a one-time price; plans need a recurring (monthly) price.", mode);
                }
            }

            return new SetupVerifyResult(true,
                $"Stripe account {account} reachable in {mode} mode; {prices.Count.ToString(CultureInfo.InvariantCulture)} price(s) checked. Nothing was created or changed.", mode);
        }
        catch (SetupProbeException ex)
        {
            return new SetupVerifyResult(false, ex.Message, mode);
        }
    }

    private static void AddPrice(List<(string Label, string Id)> prices, string label, string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            prices.Add((label, id.Trim()));
        }
    }
}

/// <summary>Keys present and well formed, generated keys backed up and matching, directory database distinct, database role report.</summary>
internal sealed class KeysSetupVerifier(ISetupHost host, IDatabaseProbe database) : ISetupVerifier
{
    public string Id => SetupRegistry.Keys;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var problems = new List<string>();
        var notes = new List<string>();

        foreach (var purpose in SetupRegistry.KeyPurposes)
        {
            var configured = host.ConfigValue(purpose.ConfigKey);
            if (purpose.Id == "secrets-key" && string.IsNullOrWhiteSpace(configured))
            {
                configured = host.ConfigValue("Integrations:EncryptionKey") ?? host.ConfigValue("HomeAssistant:EncryptionKey");
            }

            var optional = purpose.Id is "directory-key" or "kek";
            if (string.IsNullOrWhiteSpace(configured))
            {
                if (optional)
                {
                    notes.Add($"{purpose.Label} is not set; that ADR 0023 feature stays off.");
                }
                else
                {
                    problems.Add($"{purpose.Label} is not set. Generate one here and set {purpose.EnvironmentName} on the host, then restart.");
                }

                continue;
            }

            var wellFormed = purpose.Shape == KeyShape.Hex32 ? configured.Trim().Length >= 32 : SetupKeys.IsBase64Bytes32(configured);
            if (!wellFormed)
            {
                problems.Add($"{purpose.Label} ({purpose.EnvironmentName}) is not valid: " + (purpose.Shape == KeyShape.Hex32 ? "use at least 32 characters." : "use 32 random bytes, base64 encoded."));
                continue;
            }

            if (purpose.Id == "tenant-signing-key" && string.Equals(configured.Trim(), host.ConfigValue("Api:Key")?.Trim(), StringComparison.Ordinal))
            {
                problems.Add("The tenant signing key must differ from Api:Key.");
            }

            if (context.Flags.TryGetValue(SetupRegistry.KeyIdFlag(purpose.Id), out var generatedId) && generatedId is not null)
            {
                if (!string.Equals(generatedId, SetupKeys.KeyId(configured.Trim()), StringComparison.Ordinal))
                {
                    problems.Add($"{purpose.Label} on the host (id {SetupKeys.KeyId(configured.Trim())}) is not the one generated here (id {generatedId}).");
                }
                else if (!context.Flags.TryGetValue(SetupRegistry.KeyBackupFlag(purpose.Id), out var backed) || backed != "true")
                {
                    problems.Add($"Confirm you backed up the {purpose.Label}: it cannot be shown again.");
                }
            }
        }

        var directory = host.ConfigValue("ConnectionStrings:directory");
        var ledger = host.ConfigValue("ConnectionStrings:flowledger");
        if (!string.IsNullOrWhiteSpace(host.ConfigValue("TenantProtection:DirectoryKey")))
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                problems.Add("A directory key is set but ConnectionStrings:directory is not. The directory store needs its own database.");
            }
            else if (SameDatabase(directory, ledger))
            {
                problems.Add("ConnectionStrings:directory points at the ledger database. Give the directory store a database of its own.");
            }
        }

        notes.Add("The identity database is separate from the ledger by construction: the web host refuses to start when Signup is on and ConnectionStrings:identity equals ConnectionStrings:flowledger.");

        try
        {
            var role = await database.InspectAsync(ct);
            notes.Add(role.IsSuperuser || role.BypassesRowLevelSecurity
                ? $"Database role {role.CurrentUser} is a superuser or bypasses row-level security; run the API as a plain role before turning row-level security on (ADR 0023 P3)."
                : $"Database role {role.CurrentUser} is a plain role (no superuser, no row-level-security bypass).");
        }
        catch (SetupProbeException ex)
        {
            problems.Add(ex.Message);
        }

        return problems.Count == 0
            ? new SetupVerifyResult(true, string.Join(' ', notes))
            : new SetupVerifyResult(false, string.Join(' ', problems));
    }

    /// <summary>Same server, port and database name (the parts that make two connection strings the same database).</summary>
    internal static bool SameDatabase(string? a, string? b)
    {
        static string? Part(Dictionary<string, string> kv, params string[] names) => names.Select(n => kv.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var x = Parse(a);
        var y = Parse(b);
        return string.Equals(Part(x, "host", "server"), Part(y, "host", "server"), StringComparison.OrdinalIgnoreCase)
               && string.Equals(Part(x, "port") ?? "5432", Part(y, "port") ?? "5432", StringComparison.Ordinal)
               && string.Equals(Part(x, "database", "db"), Part(y, "database", "db"), StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> Parse(string connectionString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                result[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
        }

        return result;
    }
}

/// <summary>Shows what the <c>--rollout</c> command last recorded. Read-only: the wizard never runs migrations or backfills.</summary>
internal sealed class RolloutSetupVerifier : ISetupVerifier
{
    public string Id => SetupRegistry.Rollout;

    public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Flags.TryGetValue(SetupRegistry.RolloutStatusFlag, out var status);
        context.Flags.TryGetValue(SetupRegistry.RolloutDetailFlag, out var detail);
        var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : " " + detail;
        var result = status switch
        {
            "ok" => new SetupVerifyResult(true, "The last rollout applied and verified every stage." + suffix),
            "planned" => new SetupVerifyResult(false, "Preflight passed and the dry runs are clean, but nothing has been applied. Run --rollout --apply." + suffix),
            "blocked" => new SetupVerifyResult(false, "Preflight is blocked; nothing was changed." + suffix),
            "failed" => new SetupVerifyResult(false, "A stage failed. Fix the cause and run --rollout --apply again (it resumes safely)." + suffix),
            _ => new SetupVerifyResult(false, "No rollout has been run. Run dotnet FlowLedger.Api.dll --rollout on the api host."),
        };
        return Task.FromResult(result);
    }
}

/// <summary>Shows whether tenant roles are enforced on this API (#353). Read-only; it cannot see the Web app's copy of the flag, so the message says both must match.</summary>
internal sealed class RolesSetupVerifier(Users.TenantRolesOptions? options = null) : ISetupVerifier
{
    public string Id => SetupRegistry.Roles;

    public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct) =>
        Task.FromResult(options is { Enabled: true }
            ? new SetupVerifyResult(true, "Roles are enforced on this API. Confirm the Web app has Tenancy__Roles__Enabled=true too, and that Linked logins shows you as owner.")
            : new SetupVerifyResult(false, "Roles are off: every linked login is an owner. To enable, deploy the new Web build first, then set Tenancy__Roles__Enabled=true on the API and the Web app."));
}

/// <summary>
/// Reads the stored results of the pre-flight rehearsals (issue #338). Read-only: it runs nothing (the actions are the hub's buttons), so Verify only
/// refreshes this step's own status from what the four stages last recorded.
/// </summary>
internal sealed class RehearsalSetupVerifier(RehearsalService rehearsals) : ISetupVerifier
{
    public string Id => SetupRegistry.Rehearsal;

    public async Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        var overview = await rehearsals.GetOverviewAsync(ct);
        var outstanding = overview.Stages.Where(s => s.State is not (RehearsalState.Passed or RehearsalState.NotApplicable)).Select(s => s.Title).ToList();
        return outstanding.Count == 0
            ? new SetupVerifyResult(true, "Every rehearsal has passed (or has nothing to rehearse on this host).")
            : new SetupVerifyResult(false, $"{overview.PassedCount} of {overview.TotalCount} rehearsals passed. Still to do: {string.Join("; ", outstanding)}.");
    }
}

/// <summary>Provider steps with no safe read-only call to make: required fields are checked by the service, nothing else is claimed.</summary>
internal sealed class PresenceSetupVerifier : ISetupVerifier
{
    public string Id => "presence";

    public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct) =>
        Task.FromResult(new SetupVerifyResult(true, "All required values are set. FlowLedger makes no call to this provider from the wizard; test the connector itself on the Connectors page."));
}

/// <summary>Social providers: credentials present; Apple needs a secret or the three values that generate one.</summary>
internal sealed class SocialSetupVerifier : ISetupVerifier
{
    public string Id => "social";

    public Task<SetupVerifyResult> VerifyAsync(SetupVerifyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Step.Id == "social-apple"
            && context.Get("client-secret") is null
            && (context.Get("team-id") is null || context.Get("key-id") is null || context.Get("private-key") is null))
        {
            return Task.FromResult(new SetupVerifyResult(false, "Apple needs either a client secret (JWT), or the team id, key id and private key together."));
        }

        return Task.FromResult(new SetupVerifyResult(true,
            "Credentials are set. Register the redirect URI shown above in the provider console, then try the sign-in button; the wizard cannot call the provider for you."));
    }
}
