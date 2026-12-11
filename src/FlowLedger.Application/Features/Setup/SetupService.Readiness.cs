namespace FlowLedger.Application.Features.Setup;

internal sealed partial class SetupService
{
    /// <summary>
    /// What <c>/ready</c> reports about the wizard (#338): the required steps that are not verified yet, how many optional ones are open, and which
    /// switched-on modes still lack a verified step. Names are registry titles only: no value, key, URL or gate message leaves here.
    /// </summary>
    public async Task<SetupReadiness> GetReadinessAsync(CancellationToken ct)
    {
        if (!host.Enabled)
        {
            return SetupReadiness.Off;
        }

        var snapshot = await LoadAsync(ct);
        var open = SetupRegistry.Steps.Where(s => snapshot.Status(s.Id) != SetupStepStatus.Verified).ToList();
        var modeBlockers = new List<string>();
        foreach (var field in SetupRegistry.Find(SetupRegistry.GoLive)!.Fields)
        {
            if (ModeGateId(field.Key, host.ConfigValue(field.ConfigKey)?.Trim()) is not { } gateId)
            {
                continue;
            }

            var missing = GateSteps[gateId].Where(id => snapshot.Status(id) != SetupStepStatus.Verified).Select(id => SetupRegistry.Find(id)!.Title).ToList();
            if (missing.Count > 0)
            {
                modeBlockers.Add($"{GateLabels[gateId]} is on but needs: {string.Join(", ", missing)}");
            }
        }

        return new SetupReadiness(
            true,
            snapshot.States.Count > 0,
            [.. open.Where(s => !s.Optional).Select(s => s.Title)],
            open.Count(s => s.Optional),
            modeBlockers);
    }

    /// <summary>The steps that must be verified before each mode may be switched on (billing also validates its configuration, which is not a step).</summary>
    private static readonly Dictionary<string, string[]> GateSteps = new(StringComparer.Ordinal)
    {
        ["signup-invite"] = [SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Smtp],
        ["signup-open"] = [SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Smtp, SetupRegistry.Turnstile],
        ["billing-enabled"] = [SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Stripe],
    };

    private static readonly Dictionary<string, string> GateLabels = new(StringComparer.Ordinal)
    {
        ["signup-invite"] = "Sign-up Invite",
        ["signup-open"] = "Sign-up Open",
        ["billing-enabled"] = "Billing Enabled",
    };

    /// <summary>The readiness gate a go-live field value needs, or null for the always-allowed values (Closed, Disabled).</summary>
    private static string? ModeGateId(string fieldKey, string? value) => (fieldKey, value) switch
    {
        (SetupRegistry.SignupModeKey, "Invite") => "signup-invite",
        (SetupRegistry.SignupModeKey, "Open") => "signup-open",
        (SetupRegistry.BillingModeKey, "Enabled") => "billing-enabled",
        _ => null,
    };
}
