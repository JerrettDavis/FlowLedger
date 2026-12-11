using System.Globalization;

namespace FlowLedger.Application.Features.Setup;

internal sealed record StripeProductRef(string Id, string Name);

internal sealed record StripePriceRef(string Id, string ProductId, long? UnitAmount, string Currency, bool Active, bool Recurring, string? Interval);

internal sealed record StripeWebhookRef(string Id, string Url, IReadOnlyList<string> Events, string Status);

/// <summary>The one time Stripe returns a webhook signing secret is when the endpoint is created. It must be stored immediately and never shown.</summary>
internal sealed record StripeWebhookCreated(string Id, string Secret)
{
    public override string ToString() => "StripeWebhookCreated { secret redacted }";
}

internal sealed record StripePortalRef(string Id, string? ReturnUrl);

/// <summary>
/// Port: the Stripe calls that create things, used only by the provisioning action (a dry run uses the Find* calls alone). Everything FlowLedger creates is
/// found again by a stable handle: a price by its <c>lookup_key</c>, a product and the portal configuration by metadata, a webhook endpoint by its URL.
/// Failures throw <see cref="SetupProbeException"/> with an actionable message that never contains the key.
/// </summary>
internal interface IStripeProvisioningClient
{
    Task<StripeProductRef?> FindProductAsync(string secretKey, string catalogueId, CancellationToken ct);

    Task<StripeProductRef> CreateProductAsync(string secretKey, string catalogueId, string name, CancellationToken ct);

    Task<StripePriceRef?> FindPriceAsync(string secretKey, string lookupKey, CancellationToken ct);

    /// <param name="transferLookupKey">Move the lookup key off an archived price onto this one.</param>
    Task<StripePriceRef> CreatePriceAsync(string secretKey, string productId, string lookupKey, string catalogueId, long unitAmount, string currency, bool transferLookupKey, CancellationToken ct);

    Task<StripeWebhookRef?> FindWebhookAsync(string secretKey, string url, CancellationToken ct);

    Task<StripeWebhookCreated> CreateWebhookAsync(string secretKey, string url, IReadOnlyList<string> events, CancellationToken ct);

    Task SetWebhookEventsAsync(string secretKey, string webhookId, IReadOnlyList<string> events, CancellationToken ct);

    Task DeleteWebhookAsync(string secretKey, string webhookId, CancellationToken ct);

    Task<StripePortalRef?> FindPortalAsync(string secretKey, CancellationToken ct);

    /// <summary>Creates the FlowLedger portal configuration, or updates <paramref name="existingId"/> to the same settings.</summary>
    Task<StripePortalRef> UpsertPortalAsync(string secretKey, string? existingId, string returnUrl, CancellationToken ct);
}

/// <summary>One thing the provisioning run did (or, in a dry run, would do). <see cref="Operation"/> is create, update, reuse, replace, skip, warn or fail.</summary>
internal sealed record StripeProvisionAction(string Target, string Operation, string Detail);

internal sealed record StripeProvisionOutcome(
    bool DryRun,
    bool Ok,
    string Mode,
    string Summary,
    IReadOnlyList<StripeProvisionAction> Actions,
    IReadOnlyList<string> SavedFields,
    SetupVerifyOutcome? Verification);

/// <summary>One sellable thing from the billing catalogue (<c>Billing</c> configuration, ADR 0024 / #309): what Stripe needs a product and a monthly price for.</summary>
internal sealed record StripeCatalogueItem(string CatalogueId, string Name, decimal MonthlyPrice, string Kind, string? Id)
{
    /// <summary>The Stripe price lookup key; the stable handle that makes provisioning idempotent.</summary>
    public string LookupKey => $"flowledger_{CatalogueId}_monthly";

    public long UnitAmount => (long)Math.Round(MonthlyPrice * 100m, MidpointRounding.AwayFromZero);
}

/// <summary>Reads the sellable catalogue from configuration the same way the host binds <c>Billing</c>: base plan, connectivity (when sold as a line), add-ons, packages.</summary>
internal static class StripeCatalogueReader
{
    internal const int MaxEntries = 32;

    public static IReadOnlyList<StripeCatalogueItem> Read(ISetupHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var items = new List<StripeCatalogueItem>
        {
            new("base", host.ConfigValue("Billing:BasePlan:Name") ?? "Base", Money(host, "Billing:BasePlan:MonthlyPrice"), "base", null),
        };

        var included = string.Equals(host.ConfigValue("Billing:Connectivity:Included"), "true", StringComparison.OrdinalIgnoreCase);
        var standalone = string.Equals(host.ConfigValue("Billing:Connectivity:Standalone"), "true", StringComparison.OrdinalIgnoreCase);
        if (!included || standalone)
        {
            items.Add(new("connectivity", "Connectivity", Money(host, "Billing:Connectivity:MonthlyMinimum"), "connectivity", null));
        }

        for (var i = 0; i < MaxEntries && host.ConfigValue($"Billing:AddOns:{Index(i)}:Id") is { Length: > 0 } id; i++)
        {
            items.Add(new($"addon_{Slug(id)}", host.ConfigValue($"Billing:AddOns:{Index(i)}:Name") ?? id, Money(host, $"Billing:AddOns:{Index(i)}:MonthlyPrice"), "addon", id));
        }

        for (var i = 0; i < MaxEntries && host.ConfigValue($"Billing:Packages:{Index(i)}:Id") is { Length: > 0 } id; i++)
        {
            items.Add(new($"package_{Slug(id)}", host.ConfigValue($"Billing:Packages:{Index(i)}:Name") ?? id, Money(host, $"Billing:Packages:{Index(i)}:MonthlyPrice"), "package", id));
        }

        return items;
    }

    private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);

    private static decimal Money(ISetupHost host, string key) =>
        decimal.TryParse(host.ConfigValue(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;

    private static string Slug(string id) => new([.. id.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_')]);
}

/// <summary>
/// Creates what Stripe needs for the billing catalogue from the catalogue itself (#338): a product and monthly price per sellable item, the webhook
/// endpoint (capturing its signing secret straight into the wizard's sealed store), and the customer portal configuration. Safe to repeat: prices are
/// found by lookup key, products and the portal configuration by metadata, the webhook by URL. A dry run only reads. A live key needs the live
/// confirmation the Stripe step already enforces. The key and the webhook secret never appear in an outcome.
/// </summary>
internal sealed class StripeProvisioningService(
    ISetupStore store,
    ISetupHost host,
    IStripeProvisioningClient stripe,
    SetupService setup,
    TimeProvider clock)
{
    internal static readonly IReadOnlyList<string> WebhookEvents =
    [
        "checkout.session.completed",
        "customer.subscription.created",
        "customer.subscription.updated",
        "customer.subscription.deleted",
        "invoice.paid",
        "invoice.payment_failed",
    ];

    private const string SecretKeyConfig = "Billing:Stripe:SecretKey";
    private const string WebhookSecretConfig = "Billing:Stripe:WebhookSecret";
    private const string PortalReturnConfig = "Billing:Stripe:PortalReturnUrl";
    private const string BaseConfig = "Billing:BasePlan:PriceId";
    private const string ConnectivityConfig = "Billing:Connectivity:PriceId";

    public async Task<SetupResult<StripeProvisionOutcome>> RunAsync(bool dryRun, bool replaceWebhook, CancellationToken ct)
    {
        var values = (await store.LoadValuesAsync(ct)).ToDictionary(v => v.ConfigKey, StringComparer.Ordinal);
        string? Effective(string key) => host.EnvironmentValue(key) is { Length: > 0 } env ? env : values.TryGetValue(key, out var v) ? v.Value : null;

        var key = Effective(SecretKeyConfig)?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return SetupResult<StripeProvisionOutcome>.Fail(400, "Stripe key missing", "Save the Stripe secret key on the Stripe step first.");
        }

        var mode = SetupFieldValidator.StripeKeyMode(key);
        if (mode is null)
        {
            return SetupResult<StripeProvisionOutcome>.Fail(400, "Not a Stripe key", "The saved key is not a Stripe secret or restricted key.");
        }

        if (mode == "live" && !(values.TryGetValue(SetupRegistry.LiveConfirmedFlag, out var flag) && flag.Value == "true"))
        {
            return SetupResult<StripeProvisionOutcome>.Fail(409, "Live mode is not confirmed", "This is a live-mode key. Confirm live mode on the Stripe step first, or use a test-mode key.");
        }

        var publicBase = (host.EnvironmentValue("Signup:PublicBaseUrl") ?? values.GetValueOrDefault("Signup:PublicBaseUrl")?.Value ?? host.ConfigValue("Signup:PublicBaseUrl"))?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(publicBase))
        {
            return SetupResult<StripeProvisionOutcome>.Fail(409, "Public address missing", "The webhook URL is built from the public address. Set and verify the Public address step first.");
        }

        if (!dryRun && !store.CanStoreSecrets)
        {
            return SetupResult<StripeProvisionOutcome>.Fail(409, "No encryption key",
                "The webhook signing secret is stored encrypted and this server has no encryption key. Generate one in the Keys step and restart, or run a dry run.");
        }

        var catalogue = StripeCatalogueReader.Read(host);
        var invalid = catalogue.Where(c => c.UnitAmount <= 0).Select(c => c.Name).ToList();
        if (invalid.Count > 0)
        {
            return SetupResult<StripeProvisionOutcome>.Fail(400, "Catalogue has no price",
                $"Billing:*:MonthlyPrice must be greater than zero for: {string.Join(", ", invalid)}.");
        }

        var currency = (host.ConfigValue("Setup:Stripe:Currency") ?? "usd").Trim().ToLowerInvariant();
        var actions = new List<StripeProvisionAction>();
        var saved = new List<string>();
        var priceIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var ok = true;

        try
        {
            foreach (var item in catalogue)
            {
                var (action, priceId) = await EnsurePriceAsync(key, item, currency, dryRun, ct);
                actions.Add(action);
                ok &= action.Operation != "fail";
                if (priceId is not null)
                {
                    priceIds[item.CatalogueId] = priceId;
                }
            }

            var writes = PriceWrites(catalogue, priceIds, actions);
            if (!dryRun && writes.Count > 0)
            {
                await store.SaveValuesAsync(SetupRegistry.Stripe, writes, clock.GetUtcNow(), ct);
                saved.AddRange(writes.Select(w => w.ConfigKey));
            }

            var webhookUrl = publicBase + "/api/billing/stripe/webhook";
            var (hookAction, secret) = await EnsureWebhookAsync(key, webhookUrl, Effective(WebhookSecretConfig), host.EnvironmentValue(WebhookSecretConfig) is not null, dryRun, replaceWebhook, ct);
            actions.Add(hookAction);
            ok &= hookAction.Operation != "fail";
            if (secret is not null)
            {
                // Persist before anything else can fail: this is the only time Stripe shows the secret.
                await store.SaveValuesAsync(SetupRegistry.Stripe, [new SetupValueWrite(WebhookSecretConfig, secret, true)], clock.GetUtcNow(), ct);
                saved.Add(WebhookSecretConfig);
            }

            var returnUrl = Effective(PortalReturnConfig)?.Trim() is { Length: > 0 } configured ? configured : publicBase + "/settings";
            var portalAction = await EnsurePortalAsync(key, returnUrl, dryRun, ct);
            actions.Add(portalAction);
            ok &= portalAction.Operation != "fail";
        }
        catch (SetupProbeException ex)
        {
            actions.Add(new StripeProvisionAction("Stripe", "fail", ex.Message));
            ok = false;
        }

        SetupVerifyOutcome? verification = null;
        if (!dryRun && ok)
        {
            var verified = await setup.VerifyAsync(SetupRegistry.Stripe, ct);
            verification = verified.Value;
            ok = verified.Ok && verified.Value!.Ok;
        }

        var summary = dryRun
            ? "Dry run: nothing was created or changed in Stripe. " + (ok ? "Run it for real to apply the plan." : "Fix the failed items first.")
            : ok
                ? $"Stripe is provisioned in {mode} mode and the step verified."
                : "Provisioning stopped before everything was in place; what succeeded is saved. Fix the failed items and run it again (it is safe to repeat).";
        if (!dryRun)
        {
            // The pre-flight rehearsals hub shows this result (status, date, one line, mode); nothing secret is recorded.
            await RehearsalFlags.RecordAsync(store, RehearsalStages.Stripe, clock.GetUtcNow(),
            [
                ("status", ok ? RehearsalState.Passed : RehearsalState.Failed),
                ("date", RehearsalFlags.Date(clock.GetUtcNow())),
                ("detail", ok ? $"Created or reused the products, prices, webhook endpoint and portal configuration in {mode} mode, and the Stripe step verified." : summary),
                ("mode", mode),
            ], ct);
        }

        return SetupResult<StripeProvisionOutcome>.Success(new StripeProvisionOutcome(dryRun, ok, mode, summary, actions, saved, verification));
    }

    private async Task<(StripeProvisionAction Action, string? PriceId)> EnsurePriceAsync(string key, StripeCatalogueItem item, string currency, bool dryRun, CancellationToken ct)
    {
        var target = $"Price {item.LookupKey}";
        var existing = await stripe.FindPriceAsync(key, item.LookupKey, ct);
        if (existing is { Active: true } && existing.Recurring && existing.Interval == "month"
            && existing.UnitAmount == item.UnitAmount && string.Equals(existing.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            return (new StripeProvisionAction(target, "reuse", $"{existing.Id} already matches the catalogue ({Format(item.MonthlyPrice)} {currency}/month)."), existing.Id);
        }

        if (existing is { Active: true })
        {
            // Stripe prices are immutable and existing subscribers keep theirs, so a changed catalogue price is never swapped silently.
            return (new StripeProvisionAction(target, "warn",
                $"{existing.Id} exists but differs from the catalogue (Stripe has {FormatCents(existing.UnitAmount)} {existing.Currency}/{existing.Interval ?? "one-time"}, the catalogue says {Format(item.MonthlyPrice)} {currency}/month). " +
                "Reusing it. To change the price, archive it in the Stripe dashboard and run this again to create the replacement."), existing.Id);
        }

        var transfer = existing is not null;
        if (dryRun)
        {
            return (new StripeProvisionAction(target, "create", (transfer ? "Would replace the archived price. " : string.Empty) + $"Would create product '{item.Name}' (if missing) and a {Format(item.MonthlyPrice)} {currency}/month price."), null);
        }

        var product = await stripe.FindProductAsync(key, item.CatalogueId, ct) ?? await stripe.CreateProductAsync(key, item.CatalogueId, item.Name, ct);
        var created = await stripe.CreatePriceAsync(key, product.Id, item.LookupKey, item.CatalogueId, item.UnitAmount, currency, transfer, ct);
        return (new StripeProvisionAction(target, "create", $"Created {created.Id} on product {product.Id}."), created.Id);
    }

    private List<SetupValueWrite> PriceWrites(IReadOnlyList<StripeCatalogueItem> catalogue, Dictionary<string, string> priceIds, List<StripeProvisionAction> actions)
    {
        var wanted = new List<(string ConfigKey, string Value)>();
        if (priceIds.TryGetValue("base", out var baseId))
        {
            wanted.Add((BaseConfig, baseId));
        }

        if (priceIds.TryGetValue("connectivity", out var connectivityId))
        {
            wanted.Add((ConnectivityConfig, connectivityId));
        }

        var pairs = catalogue.Where(c => c.Id is not null && priceIds.ContainsKey(c.CatalogueId)).Select(c => $"{c.Id}={priceIds[c.CatalogueId]}").ToList();
        if (pairs.Count > 0)
        {
            wanted.Add((SetupRegistry.AddOnPricesKey, string.Join(", ", pairs)));
        }

        var writes = new List<SetupValueWrite>();
        foreach (var (configKey, value) in wanted)
        {
            if (host.EnvironmentValue(configKey) is not null)
            {
                actions.Add(new StripeProvisionAction("Saved price ids", "skip", $"{configKey.Replace(":", "__", StringComparison.Ordinal)} is set by the environment and wins over the wizard; update it there to {value}."));
                continue;
            }

            writes.Add(new SetupValueWrite(configKey, value, false));
        }

        return writes;
    }

    private async Task<(StripeProvisionAction Action, string? Secret)> EnsureWebhookAsync(
        string key, string url, string? knownSecret, bool secretLocked, bool dryRun, bool replace, CancellationToken ct)
    {
        const string target = "Webhook endpoint";
        var existing = await stripe.FindWebhookAsync(key, url, ct);
        if (existing is null)
        {
            if (secretLocked)
            {
                return (new StripeProvisionAction(target, "skip",
                    "The webhook signing secret is set by the environment, so the wizard cannot store a new one. Remove Billing__Stripe__WebhookSecret from the environment or create the endpoint yourself."), null);
            }

            return dryRun
                ? (new StripeProvisionAction(target, "create", $"Would create {url} for {WebhookEvents.Count.ToString(CultureInfo.InvariantCulture)} events and store its signing secret (sealed)."), null)
                : await CreateWebhookAsync(key, url, ct);
        }

        if (!string.IsNullOrWhiteSpace(knownSecret))
        {
            var missing = WebhookEvents.Except(existing.Events, StringComparer.Ordinal).ToList();
            if (missing.Count == 0 || existing.Events.Contains("*", StringComparer.Ordinal))
            {
                return (new StripeProvisionAction(target, "reuse", $"{existing.Id} already receives every event FlowLedger needs; the saved signing secret is kept."), null);
            }

            if (dryRun)
            {
                return (new StripeProvisionAction(target, "update", $"Would add events to {existing.Id}: {string.Join(", ", missing)}."), null);
            }

            await stripe.SetWebhookEventsAsync(key, existing.Id, [.. existing.Events.Union(WebhookEvents, StringComparer.Ordinal)], ct);
            return (new StripeProvisionAction(target, "update", $"Added events to {existing.Id}: {string.Join(", ", missing)}."), null);
        }

        // The endpoint exists but its secret is unknown here, and Stripe only reveals a secret at creation.
        if (replace && secretLocked)
        {
            return (new StripeProvisionAction(target, "fail", "The webhook signing secret is set by the environment; remove it there before replacing the endpoint."), null);
        }

        if (!replace)
        {
            return (new StripeProvisionAction(target, "fail",
                $"{existing.Id} already exists for this URL but its signing secret is not saved here, and Stripe shows a secret only when the endpoint is created. " +
                "Paste its signing secret on the Stripe step, or run again with replace-webhook to delete and recreate it."), null);
        }

        if (dryRun)
        {
            return (new StripeProvisionAction(target, "replace", $"Would delete {existing.Id} and create a new endpoint, storing its new signing secret."), null);
        }

        await stripe.DeleteWebhookAsync(key, existing.Id, ct);
        var (created, secret) = await CreateWebhookAsync(key, url, ct);
        return (new StripeProvisionAction(target, "replace", $"Deleted {existing.Id}. " + created.Detail), secret);
    }

    private async Task<(StripeProvisionAction Action, string? Secret)> CreateWebhookAsync(string key, string url, CancellationToken ct)
    {
        var created = await stripe.CreateWebhookAsync(key, url, WebhookEvents, ct);
        return (new StripeProvisionAction("Webhook endpoint", "create", $"Created {created.Id} and captured its signing secret (stored encrypted, never shown)."), created.Secret);
    }

    private async Task<StripeProvisionAction> EnsurePortalAsync(string key, string returnUrl, bool dryRun, CancellationToken ct)
    {
        const string target = "Customer portal configuration";
        var existing = await stripe.FindPortalAsync(key, ct);
        if (existing is not null && string.Equals(existing.ReturnUrl, returnUrl, StringComparison.Ordinal))
        {
            return new StripeProvisionAction(target, "reuse", $"{existing.Id} already returns to {returnUrl}.");
        }

        if (dryRun)
        {
            return new StripeProvisionAction(target, existing is null ? "create" : "update", $"Would {(existing is null ? "create" : "update " + existing.Id)} the portal configuration (invoice history, payment method, cancel at period end; return to {returnUrl}).");
        }

        var portal = await stripe.UpsertPortalAsync(key, existing?.Id, returnUrl, ct);
        return new StripeProvisionAction(target, existing is null ? "create" : "update", $"{(existing is null ? "Created" : "Updated")} {portal.Id}; returns to {returnUrl}.");
    }

    private static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatCents(long? cents) => cents is null ? "?" : Format(cents.Value / 100m);
}
