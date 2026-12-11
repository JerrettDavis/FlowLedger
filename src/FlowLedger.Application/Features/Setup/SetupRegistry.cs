namespace FlowLedger.Application.Features.Setup;

/// <summary>
/// The wizard's steps, defined in code and ordered. Adding a provider is adding one <see cref="SetupStepDefinition"/> here (fields, help, links, a
/// verifier id); the store, API and UI are generic over it. Every field names the configuration key it feeds, so what the wizard persists is exactly
/// what the host would otherwise read from the environment.
/// </summary>
internal static class SetupRegistry
{
    public const string PublicBaseUrl = "public-base-url";
    public const string Keys = "keys";
    public const string Smtp = "smtp";
    public const string Turnstile = "turnstile";
    public const string Stripe = "stripe";
    public const string SimpleFin = "simplefin";
    public const string Mx = "mx";
    public const string GoLive = "go-live";
    public const string Rollout = "rollout";
    public const string Roles = "roles";
    public const string Rehearsal = "rehearsal";
    public const string Quiltt = "quiltt";
    public const string SocialVerifier = "social";

    /// <summary>The path each social provider's ASP.NET Core handler listens on (its default callback path). The wizard shows, and the live check validates, base URL + this path.</summary>
    private static readonly Dictionary<string, string> SocialCallbackPaths = new(StringComparer.Ordinal)
    {
        ["social-google"] = "signin-google",
        ["social-facebook"] = "signin-facebook",
        ["social-microsoft"] = "signin-microsoft",
        ["social-x"] = "signin-twitter",
        ["social-apple"] = "signin-apple",
    };

    /// <summary>The exact redirect URI to register for a social step (a placeholder origin until the public address is set), or null for any other step.</summary>
    public static string RedirectUri(string stepId, string? publicBaseUrl) =>
        (string.IsNullOrWhiteSpace(publicBaseUrl) ? "https://<your public address>" : publicBaseUrl.Trim().TrimEnd('/')) + "/" + SocialCallbackPaths[stepId];

    public static bool IsSocial(string stepId) => SocialCallbackPaths.ContainsKey(stepId);

    /// <summary>Steps whose verifier makes a read-only call to (or about) the provider and so carry a stored live-check result (#338, #308).</summary>
    public static bool SupportsLiveCheck(SetupStepDefinition step) =>
        step.VerifierId is SimpleFin or Mx or Quiltt or Turnstile or SocialVerifier;

    /// <summary>Non-secret live-check result flags: <c>setup:flag:livecheck:{step}:{status|date|detail|checks}</c>. The onboarding hub reads these through the step view.</summary>
    public static string LiveCheckFlag(string stepId, string name) => $"{FlagPrefix}livecheck:{stepId}:{name}";

    /// <summary>The <c>Signup:Mode</c> / <c>Billing:Mode</c> pair is stored as ordinary fields of the go-live step.</summary>
    /// <summary>Pseudo configuration key holding "id=price_id" pairs. The configuration source expands it to <c>Billing:AddOns:{index}:PriceId</c> or <c>Billing:Packages:{index}:PriceId</c> using the add-on and package lists in configuration.</summary>
    public const string AddOnPricesKey = "Billing:AddOnPrices";

    public const string SignupModeKey = "signup-mode";
    public const string BillingModeKey = "billing-mode";

    /// <summary>Prefix of the pseudo configuration keys that hold wizard flags (live-key confirmation, key backup confirmation). Never fed to the host.</summary>
    public const string FlagPrefix = "setup:flag:";

    /// <summary>Written by the <c>--rollout</c> operator command (issue #338): <c>ok</c>, <c>planned</c>, <c>blocked</c> or <c>failed</c>, and a one-line detail. Read-only for the wizard.</summary>
    public static string RolloutStatusFlag => FlagPrefix + "rollout:status";

    public static string RolloutDetailFlag => FlagPrefix + "rollout:detail";

    /// <summary>
    /// Non-secret rehearsal results (issue #338): <c>setup:flag:rehearsal:{stage}:{name}</c> with name status, date, detail and a few key ids. Pasted key
    /// material is never a value here.
    /// </summary>
    public static string RehearsalFlag(string stage, string name) => $"{FlagPrefix}rehearsal:{stage}:{name}";

    public static string LiveConfirmedFlag => FlagPrefix + "stripe:live-confirmed";

    public static string KeyIdFlag(string purpose) => $"{FlagPrefix}keys:{purpose}:key-id";

    public static string KeyBackupFlag(string purpose) => $"{FlagPrefix}keys:{purpose}:backup-confirmed";

    public static readonly IReadOnlyList<SetupKeyPurpose> KeyPurposes =
    [
        new("secrets-key", "Secrets encryption key", "Secrets:EncryptionKey",
            "Seals integration credentials, Home Assistant webhooks and every secret you save in this wizard. Without it the wizard refuses to store secrets.", KeyShape.Base64Bytes32),
        new("tenant-signing-key", "Tenant signing key", "Api:TenantSigningKey",
            "Signs the tenant assertion the web app sends to the API (same value on api and web). Required as soon as sign-in is on.", KeyShape.Hex32),
        new("directory-key", "Directory key", "TenantProtection:DirectoryKey",
            "Protects the tenant directory store (ADR 0023). Optional while directory protection stays off.", KeyShape.Base64Bytes32),
        new("kek", "Key-encryption key", "TenantEncryption:Kek",
            "Wraps each tenant's data key for column encryption (ADR 0023). Optional while column encryption stays off.", KeyShape.Base64Bytes32),
    ];

    public static readonly IReadOnlyList<SetupStepDefinition> Steps = Build();

    public static SetupStepDefinition? Find(string id) => Steps.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    public static bool IsFlag(string configKey) => configKey.StartsWith(FlagPrefix, StringComparison.Ordinal);

    private static List<SetupStepDefinition> Build()
    {
        var steps = new List<SetupStepDefinition>
        {
            new(PublicBaseUrl, "Public address", "Foundation",
                "The origin people reach FlowLedger at. Confirmation links, social-login redirect URIs and the Stripe webhook URL are all built from it.",
                ["Use the exact https origin of your reverse proxy, with no path and no trailing slash.", "Outside Development an http address is refused."],
                [new SetupField("url", "Public base URL", SetupFieldKind.Text, "Signup:PublicBaseUrl", SetupApply.Environment, Placeholder: "https://flow.example.com")],
                [],
                [],
                PublicBaseUrl),

            new(Keys, "Encryption and directory keys", "Foundation",
                "Generate the keys that protect stored secrets and tenant data, check the database roles, and confirm you backed the keys up.",
                [
                    "Keys are shown once, when generated. FlowLedger never stores a key that protects the database inside that database: put each one in your environment or secret store.",
                    "Back every key up somewhere that survives the server. Lose the directory key or the KEK and the data it protects cannot be recovered.",
                    "The directory store and the identity store must live in databases separate from the ledger; the API role must not be a superuser or bypass row-level security.",
                ],
                [],
                [],
                [PublicBaseUrl],
                Keys,
                Kind: SetupStepKind.Keys),

            new(Smtp, "Email (SMTP)", "Sign-up",
                "Sends confirmation and password-reset emails. Verification connects, negotiates TLS and authenticates; it sends no mail.",
                ["Prefer a transactional provider (Postmark, SES, Mailgun, your own relay) over a personal mailbox.", "Port 587 with STARTTLS is the default; 465 uses implicit TLS."],
                [
                    new SetupField("host", "SMTP host", SetupFieldKind.Text, "Email:Smtp:Host", SetupApply.Environment, Placeholder: "smtp.example.com"),
                    new SetupField("port", "Port", SetupFieldKind.Text, "Email:Smtp:Port", SetupApply.Environment, Required: false, Placeholder: "587"),
                    new SetupField("starttls", "Require STARTTLS", SetupFieldKind.Choice, "Email:Smtp:StartTls", SetupApply.Environment, Required: false, Choices: ["true", "false"]),
                    new SetupField("username", "User name", SetupFieldKind.Text, "Email:Smtp:UserName", SetupApply.Environment, Required: false),
                    new SetupField("password", "Password", SetupFieldKind.Secret, "Email:Smtp:Password", SetupApply.Environment, Required: false,
                        Help: "For a mounted secret use Email__Smtp__PasswordFile instead."),
                    new SetupField("from", "From address", SetupFieldKind.Text, "Email:Smtp:FromAddress", SetupApply.Environment, Placeholder: "no-reply@example.com"),
                    new SetupField("fromname", "From name", SetupFieldKind.Text, "Email:Smtp:FromName", SetupApply.Environment, Required: false, Placeholder: "FlowLedger"),
                ],
                [],
                [PublicBaseUrl],
                Smtp),

            new(Turnstile, "Bot protection (Cloudflare Turnstile)", "Sign-up",
                "A CAPTCHA on the register and forgot-password forms. Required before sign-up can be Open; optional for Invite.",
                ["Create a Turnstile widget for your public hostname and copy the site key and secret key."],
                [
                    new SetupField("provider", "Provider", SetupFieldKind.Choice, "Signup:Captcha:Provider", SetupApply.Environment, Choices: ["turnstile"]),
                    new SetupField("sitekey", "Site key", SetupFieldKind.Text, "Signup:Captcha:SiteKey", SetupApply.Environment),
                    new SetupField("secret", "Secret key", SetupFieldKind.Secret, "Signup:Captcha:SecretKey", SetupApply.Environment),
                ],
                [new SetupLink("Cloudflare Turnstile dashboard", "https://dash.cloudflare.com/?to=/:account/turnstile")],
                [PublicBaseUrl],
                Turnstile,
                Optional: true),
        };

        steps.Add(Social("google", "Google", "https://console.cloud.google.com/apis/credentials", "Google Cloud console: credentials",
            ["Create an OAuth client of type Web application and paste the redirect URI below as an authorised redirect URI."]));
        steps.Add(Social("facebook", "Facebook", "https://developers.facebook.com/apps", "Meta for Developers: apps",
            ["Add Facebook Login to your app and paste the redirect URI below as a valid OAuth redirect URI. The client id is the app id."]));
        steps.Add(Social("microsoft", "Microsoft", "https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade", "Microsoft Entra: app registrations",
            ["Register a Web application and paste the redirect URI below. Create a client secret under Certificates and secrets."]));
        steps.Add(Social("x", "X", "https://developer.x.com/en/portal/dashboard", "X developer portal",
            ["Enable OAuth 2.0 on your app and paste the callback URI below. FlowLedger uses the X API v2."]));
        steps.Add(Apple());

        steps.Add(new(Stripe, "Stripe billing", "Billing",
            "Connect Stripe so paid plans, add-ons and the customer portal work. Test-mode keys are accepted by default; live keys need an explicit confirmation.",
            [
                "Start in test mode: create the products and prices in the Stripe dashboard, paste their price ids below, and verify. Billing also needs the tenant directory store (TenantProtection:Directory=true), covered by the keys step.",
                "Verification only reads from Stripe (retrieve the account and each price). It never creates or changes anything.",
                "Live keys are refused until you confirm on this step that you mean to take real money.",
            ],
            [
                new SetupField("secret-key", "Secret or restricted key", SetupFieldKind.Secret, "Billing:Stripe:SecretKey", SetupApply.Api, Placeholder: "sk_test_..."),
                new SetupField("webhook-secret", "Webhook signing secret", SetupFieldKind.Secret, "Billing:Stripe:WebhookSecret", SetupApply.Api, Placeholder: "whsec_..."),
                new SetupField("success-url", "Checkout success URL", SetupFieldKind.Text, "Billing:Stripe:SuccessUrl", SetupApply.Api, Placeholder: "https://flow.example.com/billing/success"),
                new SetupField("cancel-url", "Checkout cancel URL", SetupFieldKind.Text, "Billing:Stripe:CancelUrl", SetupApply.Api, Placeholder: "https://flow.example.com/billing/cancel"),
                new SetupField("portal-return-url", "Customer portal return URL", SetupFieldKind.Text, "Billing:Stripe:PortalReturnUrl", SetupApply.Api, Placeholder: "https://flow.example.com/settings"),
                new SetupField("price-base", "Base plan price id", SetupFieldKind.Text, "Billing:BasePlan:PriceId", SetupApply.Api, Placeholder: "price_..."),
                new SetupField("price-connectivity", "Connectivity price id", SetupFieldKind.Text, "Billing:Connectivity:PriceId", SetupApply.Api, Required: false,
                    Help: "Not needed when Billing:Connectivity:Included is true and Billing:Connectivity:Standalone is false.", Placeholder: "price_..."),
                new SetupField("price-addons", "Add-on and package price ids", SetupFieldKind.Text, SetupRegistry.AddOnPricesKey, SetupApply.Api, Required: false,
                    Help: "Comma separated id=price_id pairs, using the ids from Billing:AddOns and Billing:Packages (tax, business, premium by default).", Placeholder: "tax=price_..., business=price_..., premium=price_..."),
            ],
            [
                new SetupLink("Stripe API keys (test mode)", "https://dashboard.stripe.com/test/apikeys"),
                new SetupLink("Stripe products and prices (test mode)", "https://dashboard.stripe.com/test/products"),
                new SetupLink("Stripe webhooks (test mode)", "https://dashboard.stripe.com/test/webhooks"),
                new SetupLink("Stripe customer portal settings (test mode)", "https://dashboard.stripe.com/test/settings/billing/portal"),
                new SetupLink("Stripe API keys (live mode)", "https://dashboard.stripe.com/apikeys"),
                new SetupLink("Stripe products and prices (live mode)", "https://dashboard.stripe.com/products"),
                new SetupLink("Stripe webhooks (live mode)", "https://dashboard.stripe.com/webhooks"),
                new SetupLink("Stripe customer portal settings (live mode)", "https://dashboard.stripe.com/settings/billing/portal"),
            ],
            [PublicBaseUrl],
            Stripe,
            Displays: ctx =>
            [
                new SetupDisplay("Webhook endpoint URL", (ctx.PublicBaseUrl ?? "https://<your public address>") + "/api/billing/stripe/webhook",
                    "Add this as a webhook endpoint in Stripe and subscribe it to checkout.session.completed, customer.subscription.created/updated/deleted, invoice.paid and invoice.payment_failed, then paste its signing secret above."),
            ]));

        steps.Add(new(Quiltt, "Quiltt (embedded bank connections)", "Data providers",
            "Credentials for the Quiltt connector. Verification checks the values and that the Quiltt API is reachable from this server. Quiltt has no read-only credential check (minting a session creates a profile), so the key itself is proved by the first connection.",
            ["The connector itself is switched on separately (Quiltt:Enabled); the wizard never flips it."],
            [
                new SetupField("environment", "Environment", SetupFieldKind.Choice, "Quiltt:Environment", SetupApply.Environment, Choices: ["sandbox", "production"]),
                new SetupField("api-key", "API key secret", SetupFieldKind.Secret, "Quiltt:ApiKeySecret", SetupApply.Environment),
                new SetupField("connector", "Connector id", SetupFieldKind.Text, "Quiltt:ConnectorId", SetupApply.Environment),
                new SetupField("webhook-secret", "Webhook secret", SetupFieldKind.Secret, "Quiltt:WebhookSecret", SetupApply.Environment, Required: false),
            ],
            [new SetupLink("Quiltt dashboard", "https://www.quiltt.dev/")],
            [],
            Quiltt,
            Displays: ctx => [new SetupDisplay("Webhook URL", (ctx.PublicBaseUrl ?? "https://<your public address>") + "/api/integrations/quiltt/webhooks")],
            Optional: true));

        steps.Add(new("simplefin", "SimpleFIN Bridge", "Data providers",
            "The access URL SimpleFIN Bridge gives you after you claim a setup token. Verification makes one read-only balances call to the Bridge.",
            ["The access URL contains credentials. Treat it like a password."],
            [new SetupField("access-url", "Access URL", SetupFieldKind.Secret, "SimpleFin:AccessUrl", SetupApply.Environment)],
            [new SetupLink("SimpleFIN Bridge", "https://bridge.simplefin.org/simplefin/create")],
            [],
            SimpleFin,
            Optional: true));

        steps.Add(new("mx", "MX bank data", "Data providers",
            "Credentials for the MX connector. Verification makes one read-only call to MX (list one user); nothing is created.",
            ["Use sandbox credentials until the data-environment marker says production."],
            [
                new SetupField("environment", "Environment", SetupFieldKind.Choice, "Mx:Environment", SetupApply.Environment, Choices: ["sandbox", "production"]),
                new SetupField("client-id", "Client id", SetupFieldKind.Text, "Mx:ClientId", SetupApply.Environment),
                new SetupField("api-key", "API key", SetupFieldKind.Secret, "Mx:ApiKey", SetupApply.Environment),
                new SetupField("webhook-secret", "Webhook secret", SetupFieldKind.Secret, "Mx:WebhookSecret", SetupApply.Environment, Required: false),
            ],
            [new SetupLink("MX dashboard", "https://dashboard.mx.com/")],
            [],
            Mx,
            Displays: ctx => [new SetupDisplay("Webhook URL", (ctx.PublicBaseUrl ?? "https://<your public address>") + "/api/integrations/mx/webhooks")],
            Optional: true));

        steps.Add(new(Rollout, "Data rollout (migrate and backfill)", "Go live",
            "Status of the one-command production rollout: migrations, directory population and the encryption backfills, each with a dry run, an apply and a verify. The wizard only shows the result; the command is run by you.",
            [
                "Run on the api host: dotnet FlowLedger.Api.dll --rollout (preflight and dry runs, changes nothing), then --rollout --apply.",
                "Preflight demands a verified backup (snapshot plus passing restore drill) from the last hour; add --snapshot to take one first.",
                "A rollback artifact (what ran, the snapshot to restore, the exact undo commands per stage) is written to the --artifact-dir before anything changes.",
            ],
            [],
            [],
            [Keys],
            Rollout,
            Optional: true));

        steps.Add(new(Roles, "Tenant roles", "Go live",
            "Shows whether per-login tenant roles (viewer, member, admin, owner) are enforced on this API. Read-only: the switch is a deploy setting, not a button here.",
            [
                "Deploy the new Web build first, then set Tenancy__Roles__Enabled=true on both the API and the Web app. With the flag on, an API request without a signed login header gets 403.",
                "Needs OIDC sign-in and Api__TenantSigningKey. Roles do not give anyone /setup.",
                "After switching on, open Linked logins and confirm your own login shows as owner before inviting anyone. Unset the flag to roll back; no data changes.",
            ],
            [],
            [],
            [Keys],
            Roles,
            Optional: true));

        steps.Add(new(Rehearsal, "Pre-flight rehearsals", "Go live",
            "Four rehearsals to pass before real customers arrive, in order: prove your key escrow, clear the duplicate tenant, create the Stripe objects in test mode, prove outgoing email. Each shows its stored result and runs here.",
            [
                "Do them top to bottom: the duplicate-tenant removal is refused until the escrow proof has passed, and Stripe and email are only worth trying once the data is safe.",
                "Escrow: paste the key from your escrow copy (not from this screen). It is checked against the running key and every wrapped data key, then discarded; only pass or fail and the key id are kept. Also escrow DataAdmin:Key (it is not a generated key, so it cannot be proved here).",
                "Stripe runs in test mode here. Switching to live keys and registering for Stripe Tax stay manual in the Stripe dashboard.",
                "Nothing here gates go-live: the step is optional, it only tells you what has been rehearsed.",
            ],
            [],
            [],
            [Keys],
            Rehearsal,
            Kind: SetupStepKind.Rehearsal,
            Optional: true));

        steps.Add(new(GoLive, "Go live", "Go live",
            "Choose who may sign up and whether billing is on. A mode cannot be switched on until the steps it needs are verified.",
            [
                "Sign-up Invite needs the public address, keys and email. Open also needs Turnstile.",
                "Billing Enabled needs the public address and a verified Stripe step, and the billing configuration must validate.",
                "Closed and Disabled are always allowed: they are the way back.",
            ],
            [
                new SetupField(SignupModeKey, "Sign-up mode", SetupFieldKind.Choice, "Signup:Mode", SetupApply.Environment, Choices: ["Closed", "Invite", "Open"]),
                new SetupField(BillingModeKey, "Billing mode", SetupFieldKind.Choice, "Billing:Mode", SetupApply.Api, Choices: ["Disabled", "Enabled"]),
            ],
            [],
            [PublicBaseUrl, Keys],
            null,
            Kind: SetupStepKind.GoLive));

        return steps;
    }

    private static SetupStepDefinition Social(string id, string name, string consoleUrl, string consoleLabel, IReadOnlyList<string> help) =>
        new("social-" + id, $"{name} sign-in", "Sign-up",
            $"Lets people sign in with {name}. The provider is enabled only when both credentials are present.",
            help,
            [
                new SetupField("client-id", "Client id", SetupFieldKind.Text, $"Auth:External:{ConfigName(id)}:ClientId", SetupApply.Environment),
                new SetupField("client-secret", "Client secret", SetupFieldKind.Secret, $"Auth:External:{ConfigName(id)}:ClientSecret", SetupApply.Environment),
            ],
            [new SetupLink(consoleLabel, consoleUrl)],
            [PublicBaseUrl],
            SocialVerifier,
            Displays: ctx => [new SetupDisplay("Redirect URI to register", RedirectUri("social-" + id, ctx.PublicBaseUrl),
                $"Register exactly this URI in the {name} console.")],
            Optional: true);

    private static SetupStepDefinition Apple() =>
        new("social-apple", "Apple sign-in", "Sign-up",
            "Lets people sign in with Apple. Give either a pre-made client secret (a JWT) or the team id, key id and private key so FlowLedger generates it.",
            ["Create a Services ID and a Sign in with Apple key in the Apple developer portal; the Services ID is the client id."],
            [
                new SetupField("client-id", "Services ID (client id)", SetupFieldKind.Text, "Auth:External:Apple:ClientId", SetupApply.Environment),
                new SetupField("client-secret", "Client secret (JWT)", SetupFieldKind.Secret, "Auth:External:Apple:ClientSecret", SetupApply.Environment, Required: false),
                new SetupField("team-id", "Team id", SetupFieldKind.Text, "Auth:External:Apple:TeamId", SetupApply.Environment, Required: false),
                new SetupField("key-id", "Key id", SetupFieldKind.Text, "Auth:External:Apple:KeyId", SetupApply.Environment, Required: false),
                new SetupField("private-key", "Private key (PEM)", SetupFieldKind.Secret, "Auth:External:Apple:PrivateKey", SetupApply.Environment, Required: false),
            ],
            [new SetupLink("Apple developer: Services IDs", "https://developer.apple.com/account/resources/identifiers/list/serviceId")],
            [PublicBaseUrl],
            SocialVerifier,
            Displays: ctx => [new SetupDisplay("Return URL to register", RedirectUri("social-apple", ctx.PublicBaseUrl),
                "Register exactly this URL on the Services ID.")],
            Optional: true);

    private static string ConfigName(string id) => id == "x" ? "X" : char.ToUpperInvariant(id[0]) + id[1..];
}
