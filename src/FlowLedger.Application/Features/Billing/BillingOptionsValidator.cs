namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// Pure validation of <see cref="BillingOptions"/>. Disabled billing is always valid (nothing is read), so an install without a
/// <c>Billing</c> section boots exactly as before; Enabled billing must be complete and internally consistent or the host refuses to start.
/// </summary>
internal static class BillingOptionsValidator
{
    public static IReadOnlyList<string> Validate(BillingOptions options)
    {
        var errors = new List<string>();
        if (options.Mode == BillingMode.Disabled)
        {
            return errors;
        }

        ValidateTrains(options, errors);

        if (string.IsNullOrWhiteSpace(options.BasePlan.Name))
        {
            errors.Add("Billing:BasePlan:Name is required.");
        }

        NonNegative(options.BasePlan.MonthlyPrice, "Billing:BasePlan:MonthlyPrice", errors);
        NonNegative(options.Connectivity.MonthlyMinimum, "Billing:Connectivity:MonthlyMinimum", errors);

        if (!Enum.IsDefined(options.Licence.AccrualMode))
        {
            errors.Add("Billing:Licence:AccrualMode must be Monthly or ContinuousYear.");
        }

        if (options.Licence.MonthsPerTrain < 1)
        {
            errors.Add("Billing:Licence:MonthsPerTrain must be at least 1.");
        }

        ValidateFeatureKeys(options.BasePlan.Features, "Billing:BasePlan:Features", errors);
        ValidateAddOns(options, errors);
        ValidatePackages(options, errors);
        ValidateCostPlans(options, errors);
        ValidateStripe(options, errors);
        return errors;
    }

    /// <summary>
    /// Enabled billing sells through Stripe (ADR 0024 B2), so the key, the signing secret, the redirect targets and every Price id must be
    /// present, and no Price id may be used twice (a webhook line could not be told apart). Messages name the setting, never its value.
    /// </summary>
    private static void ValidateStripe(BillingOptions options, List<string> errors)
    {
        var stripe = options.Stripe;
        if (string.IsNullOrWhiteSpace(stripe.SecretKey))
        {
            errors.Add("Billing:Stripe:SecretKey is required when Billing:Mode is Enabled.");
        }

        if (string.IsNullOrWhiteSpace(stripe.WebhookSecret))
        {
            errors.Add("Billing:Stripe:WebhookSecret is required when Billing:Mode is Enabled.");
        }

        RequireAbsoluteHttpUrl(stripe.SuccessUrl, "Billing:Stripe:SuccessUrl", errors);
        RequireAbsoluteHttpUrl(stripe.CancelUrl, "Billing:Stripe:CancelUrl", errors);
        RequireAbsoluteHttpUrl(stripe.PortalReturnUrl, "Billing:Stripe:PortalReturnUrl", errors);

        if (stripe.WebhookToleranceSeconds is < 1 or > 3600)
        {
            errors.Add("Billing:Stripe:WebhookToleranceSeconds must be between 1 and 3600.");
        }

        var priceIds = new HashSet<string>(StringComparer.Ordinal);

        void Price(string? id, string path, bool required)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                if (required)
                {
                    errors.Add($"{path} is required when Billing:Mode is Enabled.");
                }
            }
            else if (!priceIds.Add(id.Trim()))
            {
                errors.Add($"{path} repeats a Price id used elsewhere in Billing; each plan, add-on and connectivity needs its own Stripe Price.");
            }
        }

        Price(options.BasePlan.PriceId, "Billing:BasePlan:PriceId", required: true);
        for (var i = 0; i < options.AddOns.Count; i++)
        {
            Price(options.AddOns[i].PriceId, $"Billing:AddOns:{i}:PriceId", required: true);
        }

        for (var i = 0; i < options.Packages.Count; i++)
        {
            Price(options.Packages[i].PriceId, $"Billing:Packages:{i}:PriceId", required: true);
        }

        // A connectivity SKU exists whenever it is billed on top of the base plan or sold alone; either way it needs its own Price.
        Price(options.Connectivity.PriceId, "Billing:Connectivity:PriceId", required: !options.Connectivity.Included || options.Connectivity.Standalone);
    }

    private static void RequireAbsoluteHttpUrl(string? value, string path, List<string> errors)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add($"{path} must be an absolute http(s) URL.");
        }
    }

    private static void ValidateTrains(BillingOptions options, List<string> errors)
    {
        if (options.Trains.Count == 0)
        {
            errors.Add("Billing:Trains must list at least one release train.");
        }

        var seen = new List<(ReleaseTrain Train, DateTimeOffset At)>();
        for (var i = 0; i < options.Trains.Count; i++)
        {
            if (!ReleaseTrain.TryParse(options.Trains[i].Train, out var train))
            {
                errors.Add($"Billing:Trains:{i}:Train '{options.Trains[i].Train}' is not a release train (Year.Sequence).");
                continue;
            }

            if (seen.Any(s => s.Train == train))
            {
                errors.Add($"Billing:Trains lists {train} twice.");
            }

            seen.Add((train, options.Trains[i].ReleasedOn));
        }

        var ordered = seen.OrderBy(s => s.Train).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].At < ordered[i - 1].At)
            {
                errors.Add($"Billing:Trains: {ordered[i].Train} is released before {ordered[i - 1].Train}; release dates must not decrease with the train.");
            }
        }

        if (!ReleaseTrain.TryParse(options.AppReleaseTrain, out var app))
        {
            errors.Add("Billing:AppReleaseTrain is required (Year.Sequence).");
        }
        else if (seen.All(s => s.Train != app))
        {
            errors.Add($"Billing:AppReleaseTrain {app} is not in Billing:Trains.");
        }
    }

    private static void ValidateAddOns(BillingOptions options, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.AddOns.Count; i++)
        {
            var addOn = options.AddOns[i];
            if (string.IsNullOrWhiteSpace(addOn.Id))
            {
                errors.Add($"Billing:AddOns:{i}:Id is required.");
            }
            else if (!ids.Add(addOn.Id))
            {
                errors.Add($"Billing:AddOns lists '{addOn.Id}' twice.");
            }

            NonNegative(addOn.MonthlyPrice, $"Billing:AddOns:{i}:MonthlyPrice", errors);
            ValidateFeatureKeys(addOn.Features, $"Billing:AddOns:{i}:Features", errors);
        }
    }

    private static void ValidatePackages(BillingOptions options, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.Packages.Count; i++)
        {
            var package = options.Packages[i];
            if (string.IsNullOrWhiteSpace(package.Id))
            {
                errors.Add($"Billing:Packages:{i}:Id is required.");
            }
            else if (!ids.Add(package.Id))
            {
                errors.Add($"Billing:Packages lists '{package.Id}' twice.");
            }

            NonNegative(package.MonthlyPrice, $"Billing:Packages:{i}:MonthlyPrice", errors);
            ValidateFeatureKeys(package.Features, $"Billing:Packages:{i}:Features", errors);
            foreach (var addOnId in package.IncludesAddOns)
            {
                if (!options.AddOns.Any(a => string.Equals(a.Id, addOnId, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"Billing:Packages:{i}:IncludesAddOns names '{addOnId}', which is not in Billing:AddOns.");
                }
            }
        }
    }

    /// <summary>Every feature a plan, package or add-on lists must be in the code catalogue, or the grant could never match anything.</summary>
    private static void ValidateFeatureKeys(IEnumerable<string> keys, string path, List<string> errors)
    {
        foreach (var key in keys)
        {
            if (!FeatureKey.TryFrom(key, out var parsed) || FeatureCatalogue.Find(parsed) is null)
            {
                errors.Add($"{path} lists '{key}', which is not a feature in the catalogue.");
            }
        }
    }

    private static void ValidateCostPlans(BillingOptions options, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.ProviderCostPlans.Count; i++)
        {
            var plan = options.ProviderCostPlans[i];
            if (string.IsNullOrWhiteSpace(plan.Name))
            {
                errors.Add($"Billing:ProviderCostPlans:{i}:Name is required.");
            }
            else if (!names.Add(plan.Name))
            {
                errors.Add($"Billing:ProviderCostPlans lists '{plan.Name}' twice.");
            }

            NonNegative(plan.MonthlyBase, $"Billing:ProviderCostPlans:{i}:MonthlyBase", errors);
            NonNegative(plan.PerAdditionalUser, $"Billing:ProviderCostPlans:{i}:PerAdditionalUser", errors);
            if (plan.IncludedActiveUsers < 0)
            {
                errors.Add($"Billing:ProviderCostPlans:{i}:IncludedActiveUsers must not be negative.");
            }

            if (plan.CapacityAlertPercent is < 0 or > 100)
            {
                errors.Add($"Billing:ProviderCostPlans:{i}:CapacityAlertPercent must be between 0 and 100.");
            }
        }
    }

    private static void NonNegative(decimal value, string path, List<string> errors)
    {
        if (value < 0)
        {
            errors.Add($"{path} must not be negative.");
        }
    }
}
