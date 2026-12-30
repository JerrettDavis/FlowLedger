using Microsoft.Extensions.Logging;

namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// The operator setup wizard (#297). The endpoints (household policy) call this and nothing else. It owns the rules: which fields exist (the
/// registry), what may be stored (validation, environment precedence, live-key confirmation), how verification runs (verifiers behind ports) and
/// when a mode may be switched on (the readiness gate). Secrets enter through <see cref="SaveAsync"/>, live only in the store (sealed) and in
/// memory during a verify, and never leave in any result: a field view says <c>IsSet</c>, nothing more.
/// </summary>
internal sealed partial class SetupService(
    ISetupStore store,
    ISetupHost host,
    IEnumerable<ISetupVerifier> verifiers,
    ISetupBillingCheck billing,
    TimeProvider clock,
    ILogger<SetupService> logger)
{
    public const string LiveConfirmationPhrase = "USE LIVE KEYS";

    private readonly Dictionary<string, ISetupVerifier> _verifiers = verifiers.ToDictionary(v => v.Id, StringComparer.Ordinal);

    public async Task<SetupOverview> GetOverviewAsync(CancellationToken ct)
    {
        var snapshot = await LoadAsync(ct);
        return BuildOverview(snapshot);
    }

    public async Task<SetupResult<SetupStepView>> GetStepAsync(string stepId, CancellationToken ct)
    {
        if (SetupRegistry.Find(stepId) is not { } step)
        {
            return SetupResult<SetupStepView>.Fail(404, "Unknown setup step");
        }

        return SetupResult<SetupStepView>.Success(BuildStep(step, await LoadAsync(ct)));
    }

    /// <summary>
    /// Stores field values. <c>null</c> keeps what is stored, <c>""</c> clears it, anything else replaces it (after validation). Any change returns the step
    /// to "in progress": a value that was verified is unverified once it changes.
    /// </summary>
    public async Task<SetupResult<SetupStepView>> SaveAsync(string stepId, IReadOnlyDictionary<string, string?> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (SetupRegistry.Find(stepId) is not { } step)
        {
            return SetupResult<SetupStepView>.Fail(404, "Unknown setup step");
        }

        if (step.Kind != SetupStepKind.Standard)
        {
            return SetupResult<SetupStepView>.Fail(400, "This step has no fields to save", "Use the step's own actions.");
        }

        var snapshot = await LoadAsync(ct);
        var writes = new List<SetupValueWrite>();
        foreach (var (key, value) in values)
        {
            var field = step.Fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));
            if (field is null)
            {
                return SetupResult<SetupStepView>.Fail(400, "Unknown field", "That step has no such field.");
            }

            if (value is null)
            {
                continue;
            }

            if (host.EnvironmentValue(field.ConfigKey) is not null)
            {
                return SetupResult<SetupStepView>.Fail(409, "Locked by environment",
                    $"{field.Label} is set by the environment ({field.EnvironmentName}) and wins over anything saved here. Change or remove it there.");
            }

            if (value.Length == 0)
            {
                writes.Add(new SetupValueWrite(field.ConfigKey, null, field.IsSecret));
                continue;
            }

            if (field.IsSecret && !store.CanStoreSecrets)
            {
                return SetupResult<SetupStepView>.Fail(409, "No encryption key",
                    "Secrets are stored encrypted and this server has no encryption key. Set Secrets__EncryptionKey (generate one in the Keys step) and restart, then save again.");
            }

            var trimmed = value.Trim();
            if (SetupFieldValidator.Error(field, trimmed, host.IsDevelopment) is { } problem)
            {
                return SetupResult<SetupStepView>.Fail(400, "Invalid value", problem);
            }

            if (field.ConfigKey == "Billing:Stripe:SecretKey" && SetupFieldValidator.StripeKeyMode(trimmed) == "live" && !snapshot.Flag(SetupRegistry.LiveConfirmedFlag))
            {
                return SetupResult<SetupStepView>.Fail(409, "Live mode is not confirmed",
                    "That is a live-mode key. Use a test-mode key, or confirm live mode on this step first.");
            }

            writes.Add(new SetupValueWrite(field.ConfigKey, trimmed, field.IsSecret));
        }

        if (writes.Count > 0)
        {
            await store.SaveValuesAsync(step.Id, writes, clock.GetUtcNow(), ct);
        }

        return SetupResult<SetupStepView>.Success(BuildStep(step, await LoadAsync(ct)));
    }

    /// <summary>Runs the step's read-only check against the effective values (environment wins over saved) and records the outcome.</summary>
    public Task<SetupResult<SetupVerifyOutcome>> VerifyAsync(string stepId, CancellationToken ct) => RunVerifyAsync(stepId, liveOnly: false, ct);

    /// <summary>
    /// The explicit "live provider check" action (#308, #338) for the steps whose verifier calls (or reasons about) the provider: the same read-only check as
    /// Verify, with the per-line results returned and a non-secret, dated result kept for the onboarding hub (<see cref="SetupRegistry.LiveCheckFlag"/>).
    /// Steps with nothing live to check answer 400.
    /// </summary>
    public Task<SetupResult<SetupVerifyOutcome>> LiveCheckAsync(string stepId, CancellationToken ct) => RunVerifyAsync(stepId, liveOnly: true, ct);

    private async Task<SetupResult<SetupVerifyOutcome>> RunVerifyAsync(string stepId, bool liveOnly, CancellationToken ct)
    {
        if (SetupRegistry.Find(stepId) is not { } step)
        {
            return SetupResult<SetupVerifyOutcome>.Fail(404, "Unknown setup step");
        }

        if (liveOnly && !SetupRegistry.SupportsLiveCheck(step))
        {
            return SetupResult<SetupVerifyOutcome>.Fail(400, "No live check", "This step has no read-only provider check. Use Verify.");
        }

        if (step.VerifierId is null || !_verifiers.TryGetValue(step.VerifierId, out var verifier))
        {
            return SetupResult<SetupVerifyOutcome>.Fail(400, "Nothing to verify", "This step has no verification.");
        }

        var snapshot = await LoadAsync(ct);
        var values = EffectiveValues(step, snapshot);
        var secrets = step.Fields.Where(f => f.IsSecret).Select(f => values.GetValueOrDefault(f.Key)).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();

        var missing = step.Fields.Where(f => f.Required && string.IsNullOrWhiteSpace(values.GetValueOrDefault(f.Key))).Select(f => f.Label).ToList();
        SetupVerifyResult result;
        var ran = false;
        if (missing.Count > 0)
        {
            result = new SetupVerifyResult(false, "Fill in the required fields first: " + string.Join(", ", missing) + ".");
        }
        else
        {
            try
            {
                var context = new SetupVerifyContext(step, values, snapshot.FlagValues(), snapshot.Flag(SetupRegistry.LiveConfirmedFlag), snapshot.PublicBaseUrl(host));
                result = await verifier.VerifyAsync(context, ct);
                ran = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogVerifierFailed(logger, ex.GetType().Name, step.Id);
                result = new SetupVerifyResult(false, "The check could not run. See the server log for the error type, then try again.");
            }
        }

        var message = Redact(result.Message, secrets);
        var checks = result.Checks?.Select(c => new SetupCheck(Redact(c.Name, secrets), c.Outcome, Redact(c.Detail, secrets))).ToList();
        var now = clock.GetUtcNow();
        if (ran && SetupRegistry.SupportsLiveCheck(step))
        {
            // Written before the state: saving values returns a step to "in progress", and the state below is the final word.
            await RecordLiveCheckAsync(step, result.Ok, message, checks, now, ct);
        }

        await store.SetStateAsync(new SetupStepState(step.Id, result.Ok ? SetupStepStatus.Verified : SetupStepStatus.Failed, result.Ok ? now : null, result.Ok ? null : message, now), ct);
        return SetupResult<SetupVerifyOutcome>.Success(new SetupVerifyOutcome(BuildStep(step, await LoadAsync(ct)), result.Ok, message, checks));
    }

    /// <summary>Confirms (or withdraws) that live Stripe keys are intended. Needs the typed phrase to confirm.</summary>
    public async Task<SetupResult<SetupStepView>> SetLiveConfirmationAsync(bool confirmed, string? phrase, CancellationToken ct)
    {
        var step = SetupRegistry.Find(SetupRegistry.Stripe)!;
        if (confirmed && !string.Equals(phrase?.Trim(), LiveConfirmationPhrase, StringComparison.Ordinal))
        {
            return SetupResult<SetupStepView>.Fail(400, "Confirmation phrase does not match", $"Type {LiveConfirmationPhrase} exactly to confirm live mode.");
        }

        var now = clock.GetUtcNow();
        await store.SaveValuesAsync(step.Id, [new SetupValueWrite(SetupRegistry.LiveConfirmedFlag, confirmed ? "true" : null, false)], now, ct);
        return SetupResult<SetupStepView>.Success(BuildStep(step, await LoadAsync(ct)));
    }

    /// <summary>
    /// Generates a key and returns it exactly once. The wizard stores only a fingerprint (so it can later check the host holds the same key) and never
    /// the key itself: a key that protects the database must not live in it.
    /// </summary>
    public async Task<SetupResult<SetupGeneratedKey>> GenerateKeyAsync(string purposeId, CancellationToken ct)
    {
        var purpose = SetupRegistry.KeyPurposes.FirstOrDefault(p => string.Equals(p.Id, purposeId, StringComparison.Ordinal));
        if (purpose is null)
        {
            return SetupResult<SetupGeneratedKey>.Fail(404, "Unknown key");
        }

        var snapshot = await LoadAsync(ct);
        if (!string.IsNullOrWhiteSpace(host.ConfigValue(purpose.ConfigKey)) || snapshot.Flag(SetupRegistry.KeyBackupFlag(purpose.Id)))
        {
            return SetupResult<SetupGeneratedKey>.Fail(409, "A key already exists",
                $"{purpose.Label} is already configured on this host (or was generated here and confirmed). Generating another would strand what it protects; follow the key-rotation steps in the docs instead.");
        }

        var value = SetupKeys.Generate(purpose.Shape);
        var id = SetupKeys.KeyId(value);
        await store.SaveValuesAsync(SetupRegistry.Keys,
        [
            new SetupValueWrite(SetupRegistry.KeyIdFlag(purpose.Id), id, false),
            new SetupValueWrite(SetupRegistry.KeyBackupFlag(purpose.Id), null, false),
        ], clock.GetUtcNow(), ct);
        return SetupResult<SetupGeneratedKey>.Success(new SetupGeneratedKey(purpose.Id, purpose.EnvironmentName, value, id));
    }

    /// <summary>
    /// Records that the operator saved the generated key (identified by its fingerprint). For the keys whose loss is unrecoverable (the KEK and the directory
    /// key) a tick-box is not enough (#338): the operator must paste the key back from the escrow copy and its fingerprint must match the generated one.
    /// The pasted value is compared in memory and never stored, logged or returned.
    /// </summary>
    public async Task<SetupResult<SetupStepView>> ConfirmKeyBackupAsync(string purposeId, string? keyId, string? readBack, CancellationToken ct)
    {
        var purpose = SetupRegistry.KeyPurposes.FirstOrDefault(p => string.Equals(p.Id, purposeId, StringComparison.Ordinal));
        if (purpose is null)
        {
            return SetupResult<SetupStepView>.Fail(404, "Unknown key");
        }

        var snapshot = await LoadAsync(ct);
        if (snapshot.FlagValue(SetupRegistry.KeyIdFlag(purpose.Id)) is not { } generated || !string.Equals(generated, keyId, StringComparison.Ordinal))
        {
            return SetupResult<SetupStepView>.Fail(409, "Nothing to confirm", "Generate this key first, then confirm with the key id shown next to it.");
        }

        if (purpose.Id is "kek" or "directory-key"
            && (string.IsNullOrWhiteSpace(readBack) || !string.Equals(SetupKeys.KeyId(readBack.Trim()), generated, StringComparison.Ordinal)))
        {
            return SetupResult<SetupStepView>.Fail(409, "Escrow read-back does not match",
                $"Fetch the key from your escrow copy (not from this screen) and paste it back. Its fingerprint must be {generated}. Losing this key makes the data it protects unrecoverable, so a tick-box is not accepted. The CLI check is: --kek-escrow verify --escrow-file <copy>.");
        }

        await store.SaveValuesAsync(SetupRegistry.Keys, [new SetupValueWrite(SetupRegistry.KeyBackupFlag(purpose.Id), "true", false)], clock.GetUtcNow(), ct);
        return SetupResult<SetupStepView>.Success(BuildStep(SetupRegistry.Find(SetupRegistry.Keys)!, await LoadAsync(ct)));
    }

    /// <summary>
    /// Chooses the Signup and Billing modes. Anything that opens the instance up (Invite, Open, Billing Enabled) is refused until its gate is ready;
    /// Closed and Disabled are always accepted. Billing Enabled is also checked against the billing configuration validator, because an invalid
    /// Enabled configuration stops the API from starting.
    /// </summary>
    public async Task<SetupResult<SetupModeOutcome>> SetModeAsync(string? signupMode, string? billingMode, CancellationToken ct)
    {
        var step = SetupRegistry.Find(SetupRegistry.GoLive)!;
        var snapshot = await LoadAsync(ct);
        var writes = new List<SetupValueWrite>();
        var lines = new List<string>();

        if (signupMode is not null)
        {
            var field = step.Fields.Single(f => f.Key == SetupRegistry.SignupModeKey);
            var rejected = ValidateMode(field, signupMode, snapshot, out var gateProblem);
            if (rejected is not null)
            {
                return SetupResult<SetupModeOutcome>.Fail(rejected.Value, "Sign-up mode not accepted", gateProblem);
            }

            writes.Add(new SetupValueWrite(field.ConfigKey, signupMode, false));
            lines.Add($"{field.EnvironmentName}={signupMode}");
        }

        if (billingMode is not null)
        {
            if (host.FossMode)
            {
                return SetupResult<SetupModeOutcome>.Fail(404, "Unknown setting");
            }

            var field = step.Fields.Single(f => f.Key == SetupRegistry.BillingModeKey);
            var rejected = ValidateMode(field, billingMode, snapshot, out var gateProblem);
            if (rejected is not null)
            {
                return SetupResult<SetupModeOutcome>.Fail(rejected.Value, "Billing mode not accepted", gateProblem);
            }

            writes.Add(new SetupValueWrite(field.ConfigKey, billingMode, false));
        }

        if (writes.Count == 0)
        {
            return SetupResult<SetupModeOutcome>.Fail(400, "Nothing to change", "Send a signupMode, a billingMode, or both.");
        }

        var now = clock.GetUtcNow();
        await store.SaveValuesAsync(step.Id, writes, now, ct);
        await store.SetStateAsync(new SetupStepState(step.Id, SetupStepStatus.Verified, now, "Modes saved.", now), ct);
        var overview = BuildOverview(await LoadAsync(ct));
        return SetupResult<SetupModeOutcome>.Success(new SetupModeOutcome(overview, overview.RestartRequired, lines));
    }

    // ── internals ────────────────────────────────────────────────────────────

    private int? ValidateMode(SetupField field, string value, Snapshot snapshot, out string? detail)
    {
        detail = null;
        if (field.Choices is null || !field.Choices.Contains(value, StringComparer.Ordinal))
        {
            detail = $"{field.Label} must be one of: {string.Join(", ", field.Choices ?? [])}.";
            return 400;
        }

        if (host.EnvironmentValue(field.ConfigKey) is not null)
        {
            detail = $"{field.Label} is set by the environment ({field.EnvironmentName}) and wins over anything saved here.";
            return 409;
        }

        var gateId = ModeGateId(field.Key, value);
        if (gateId is null)
        {
            return null;
        }

        var gate = BuildGates(snapshot).Single(g => g.Id == gateId);
        if (!gate.Ready)
        {
            detail = "Not ready yet: " + string.Join("; ", gate.Missing) + ".";
            return 409;
        }

        return null;
    }

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        var states = (await store.LoadStatesAsync(ct)).ToDictionary(s => s.StepId, StringComparer.Ordinal);
        var values = (await store.LoadValuesAsync(ct)).ToDictionary(v => v.ConfigKey, StringComparer.Ordinal);
        return new Snapshot(states, values);
    }

    private SetupOverview BuildOverview(Snapshot snapshot)
    {
        var steps = SetupRegistry.Steps.Where(s => !host.FossMode || s.Id != SetupRegistry.Stripe).Select(s => BuildStep(s, snapshot)).ToList();
        var required = steps.Where(s => !s.Optional).ToList();
        var next = required.FirstOrDefault(s => s.Status != nameof(SetupStepStatus.Verified))?.Id;
        return new SetupOverview(
            steps,
            required.Count(s => s.Status == nameof(SetupStepStatus.Verified)),
            required.Count,
            next,
            store.CanStoreSecrets,
            steps.Any(s => s.RestartRequired),
            snapshot.PublicBaseUrl(host),
            BuildGates(snapshot));
    }

    private SetupStepView BuildStep(SetupStepDefinition step, Snapshot snapshot)
    {
        if (host.FossMode)
        {
            step = step.Id switch
            {
                SetupRegistry.GoLive => step with
                {
                    Summary = "Choose who may sign up once the required steps are verified.",
                    Help = ["Invite needs the public address, keys and email. Open also needs Turnstile. Closed is always available."],
                    Fields = [.. step.Fields.Where(f => f.Key != SetupRegistry.BillingModeKey)],
                },
                SetupRegistry.Rehearsal => step with
                {
                    Summary = "Prove your key escrow, clear duplicate tenants and verify outgoing email.",
                    Help = ["Prove key escrow before removing duplicate tenants.", step.Help[1], step.Help[^1]],
                },
                _ => step,
            };
        }

        var state = snapshot.States.GetValueOrDefault(step.Id);
        var fields = step.Fields.Select(f => BuildField(f, snapshot)).ToList();
        var restart = step.Fields.Any(f =>
            f.Apply == SetupApply.Api && host.EnvironmentValue(f.ConfigKey) is null
            && snapshot.Values.TryGetValue(f.ConfigKey, out var v) && v.UpdatedUtc > host.StartedUtc);
        var stripeKey = step.Id == SetupRegistry.Stripe ? Effective(step.Fields.First(f => f.Key == "secret-key"), snapshot) : null;
        var message = state?.LastError;

        var keys = step.Kind == SetupStepKind.Keys
            ? [.. SetupRegistry.KeyPurposes.Select(p => new SetupKeyView(
                p.Id, p.Label, p.ConfigKey, p.EnvironmentName, p.Description,
                !string.IsNullOrWhiteSpace(host.ConfigValue(p.ConfigKey))
                    || (p.Id == "secrets-key" && (!string.IsNullOrWhiteSpace(host.ConfigValue("Integrations:EncryptionKey")) || !string.IsNullOrWhiteSpace(host.ConfigValue("HomeAssistant:EncryptionKey")))),
                snapshot.FlagValue(SetupRegistry.KeyIdFlag(p.Id)),
                snapshot.Flag(SetupRegistry.KeyBackupFlag(p.Id)),
                p.Id is "directory-key" or "kek"))]
            : (IReadOnlyList<SetupKeyView>)[];

        return new SetupStepView(
            step.Id, step.Title, step.Group, step.Summary, step.Help, step.Kind.ToString(), step.Optional, step.Requires,
            step.Requires.Any(r => snapshot.Status(r) != SetupStepStatus.Verified),
            (state?.Status ?? SetupStepStatus.NotStarted).ToString(),
            state?.LastVerifiedUtc, message, state?.UpdatedUtc, restart,
            fields, step.Links, step.Displays?.Invoke(new SetupContext(snapshot.PublicBaseUrl(host))) ?? [],
            stripeKey is null ? null : SetupFieldValidator.StripeKeyMode(stripeKey),
            snapshot.Flag(SetupRegistry.LiveConfirmedFlag),
            keys,
            SetupRegistry.SupportsLiveCheck(step) ? BuildLiveCheck(step, snapshot) : null);
    }

    private SetupFieldView BuildField(SetupField field, Snapshot snapshot)
    {
        var env = host.EnvironmentValue(field.ConfigKey);
        snapshot.Values.TryGetValue(field.ConfigKey, out var stored);
        string source;
        string? shown;
        bool isSet;
        if (!string.IsNullOrWhiteSpace(env))
        {
            (source, shown, isSet) = ("environment", env, true);
        }
        else if (stored is not null && !string.IsNullOrEmpty(stored.Value))
        {
            (source, shown, isSet) = ("wizard", stored.Value, true);
        }
        else if (!string.IsNullOrWhiteSpace(host.ConfigValue(field.ConfigKey)))
        {
            (source, shown, isSet) = ("default", host.ConfigValue(field.ConfigKey), true);
        }
        else
        {
            (source, shown, isSet) = ("none", null, false);
        }

        return new SetupFieldView(
            field.Key, field.Label, field.Kind.ToString(), field.ConfigKey, field.EnvironmentName, field.Required, field.Help, field.Choices, field.Placeholder,
            field.IsSecret ? null : shown, isSet, source, source == "environment", field.Apply == SetupApply.Api ? "api" : "environment");
    }

    private string? Effective(SetupField field, Snapshot snapshot) =>
        host.EnvironmentValue(field.ConfigKey) is { Length: > 0 } env
            ? env
            : snapshot.Values.TryGetValue(field.ConfigKey, out var v) ? v.Value : null;

    private Dictionary<string, string?> EffectiveValues(SetupStepDefinition step, Snapshot snapshot) =>
        step.Fields.ToDictionary(f => f.Key, f => Effective(f, snapshot), StringComparer.Ordinal);

    /// <summary>Defence in depth: a verifier message must not carry a secret, and if one ever did it is masked before it is stored or returned.</summary>
    private static string Redact(string message, IReadOnlyList<string> secrets)
    {
        var result = message;
        foreach (var secret in secrets.Where(s => s.Length >= 6))
        {
            result = result.Replace(secret, "***", StringComparison.Ordinal);
        }

        return result.Length > 600 ? result[..600] : result;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Setup verifier for step {Step} threw {ExceptionType}.")]
    private static partial void LogVerifierFailed(ILogger logger, string exceptionType, string step);

    private sealed class Snapshot(Dictionary<string, SetupStepState> states, Dictionary<string, SetupStoredValue> values)
    {
        public Dictionary<string, SetupStepState> States { get; } = states;

        public Dictionary<string, SetupStoredValue> Values { get; } = values;

        public SetupStepStatus Status(string stepId) => States.TryGetValue(stepId, out var s) ? s.Status : SetupStepStatus.NotStarted;

        public string? FlagValue(string key) => Values.TryGetValue(key, out var v) ? v.Value : null;

        public bool Flag(string key) => string.Equals(FlagValue(key), "true", StringComparison.Ordinal);

        public Dictionary<string, string?> FlagValues() =>
            Values.Where(kv => SetupRegistry.IsFlag(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.Value, StringComparer.Ordinal);

        public string? PublicBaseUrl(ISetupHost host)
        {
            var field = SetupRegistry.Find(SetupRegistry.PublicBaseUrl)!.Fields[0];
            var raw = host.EnvironmentValue(field.ConfigKey) ?? FlagFree(field.ConfigKey) ?? host.ConfigValue(field.ConfigKey);
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().TrimEnd('/');
        }

        private string? FlagFree(string key) => Values.TryGetValue(key, out var v) ? v.Value : null;
    }
}
