namespace FlowLedger.Application.Features.Setup;

/// <summary>The readiness gates: which modes may be switched on, and what is still missing.</summary>
internal sealed partial class SetupService
{
    private List<SetupGate> BuildGates(Snapshot snapshot)
    {
        bool Verified(string id) => snapshot.Status(id) == SetupStepStatus.Verified;
        string Title(string id) => SetupRegistry.Find(id)!.Title;

        SetupGate Build(string id, string label, params string[] required)
        {
            var missing = required.Where(r => !Verified(r)).Select(r => $"verify \"{Title(r)}\"").ToList();
            return new SetupGate(id, label, missing.Count == 0, missing);
        }

        var invite = Build("signup-invite", "Sign-up: Invite", SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Smtp);
        var open = Build("signup-open", "Sign-up: Open", SetupRegistry.PublicBaseUrl, SetupRegistry.Keys, SetupRegistry.Smtp, SetupRegistry.Turnstile);
        var billingMissing = new List<string>();
        if (!Verified(SetupRegistry.PublicBaseUrl))
        {
            billingMissing.Add($"verify \"{Title(SetupRegistry.PublicBaseUrl)}\"");
        }

        if (!Verified(SetupRegistry.Keys))
        {
            billingMissing.Add($"verify \"{Title(SetupRegistry.Keys)}\"");
        }

        if (!Verified(SetupRegistry.Stripe))
        {
            billingMissing.Add($"verify \"{Title(SetupRegistry.Stripe)}\"");
        }

        billingMissing.AddRange(BillingConfigurationProblems(snapshot));
        return [invite, open, new SetupGate("billing-enabled", "Billing: Enabled", billingMissing.Count == 0, billingMissing)];
    }

    /// <summary>Billing configuration errors if Mode were Enabled (the validator that would run at startup).</summary>
    private List<string> BillingConfigurationProblems(Snapshot snapshot)
    {
        var pending = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in SetupRegistry.Steps.SelectMany(s => s.Fields).Where(f => f.Apply == SetupApply.Api && f.Key != SetupRegistry.BillingModeKey))
        {
            if (host.EnvironmentValue(field.ConfigKey) is null && snapshot.Values.TryGetValue(field.ConfigKey, out var stored) && !string.IsNullOrEmpty(stored.Value))
            {
                pending[field.ConfigKey] = stored.Value;
            }
        }

        return [.. billing.ProblemsIfEnabled(pending).Select(e => "billing configuration: " + e)];
    }
}
