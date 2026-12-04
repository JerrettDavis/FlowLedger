using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// ── Infrastructure resources ────────────────────────────────────────────────
// The database NAME is configurable so real data can live in its own database (and the data_environment guard
// then never sees demo rows): set FlowLedger:DatabaseName (e.g. "flowledger_prod") on the AppHost together with
// FlowLedger:DataDir for a separate raw-payload archive. Default stays "flowledger" (the demo database).
// FlowLedger:PostgresVolume names the data volume explicitly. Use a NEW name for real data so it never inherits
// the password/contents of an older demo volume (a persistent volume keeps the password it was first created with).
var pgVolume = builder.Configuration["FlowLedger:PostgresVolume"];
var postgresServer = builder.AddPostgres("postgres")
    .WithDataVolume(string.IsNullOrWhiteSpace(pgVolume) ? null : pgVolume, isReadOnly: false);
var postgres = postgresServer.AddDatabase("flowledger", builder.Configuration["FlowLedger:DatabaseName"] ?? "flowledger");

var redis = builder.AddRedis("redis")
    .WithDataVolume(isReadOnly: false);

// ── MX config forwarding ────────────────────────────────────────────────────
// Set Mx:* once in the AppHost (via dotnet user-secrets or env vars) and it is
// forwarded to both api and worker.  When unset, nothing is forwarded and both
// services fall back to their Simulated-provider defaults.
//
// Example (AppHost user-secrets):
//   dotnet user-secrets set "Mx:Enabled"       "true"
//   dotnet user-secrets set "Mx:ApiKey"        "your-api-key"
//   dotnet user-secrets set "Mx:ClientId"      "your-client-id"
//   dotnet user-secrets set "Mx:BaseUrl"       "https://int-api.mx.com"
//   dotnet user-secrets set "Mx:WebhookSecret" "your-webhook-secret"
//
// To restore Simulated mode:
//   dotnet user-secrets clear    (or remove the individual Mx:* keys)
static IResourceBuilder<T> WithMxConfig<T>(
    IResourceBuilder<T> resource,
    IConfiguration configuration) where T : IResourceWithEnvironment
{
    // SAFE BY DEFAULT: service-level user-secrets (src/FlowLedger.Api|Worker) may hold MX creds with
    // Mx:Enabled=true. Env vars outrank secrets, so pin Simulated unless the AppHost config says
    // otherwise. Going live is a deliberate act: `dotnet user-secrets set Mx:Enabled true` on the AppHost.
    resource = resource.WithEnvironment("Mx__Enabled", configuration["Mx:Enabled"] ?? "false");

    var mxKeys = new[] { "ApiKey", "ClientId", "BaseUrl", "WebhookSecret", "Environment" };
    foreach (var key in mxKeys)
    {
        var value = configuration[$"Mx:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"Mx__{key}", value);
        }
    }

    // Quiltt (in-app bank linking): same safe-by-default rule. Demo mode = Quiltt off, Simulated data.
    //   dotnet user-secrets set "Quiltt:Enabled" "true"  (+ ApiKeySecret, ConnectorId, WebhookSecret, Environment=sandbox|production)
    resource = resource.WithEnvironment("Quiltt__Enabled", configuration["Quiltt:Enabled"] ?? "false");
    foreach (var key in new[] { "ApiKeySecret", "ConnectorId", "WebhookSecret", "Environment", "AuthBaseUrl", "ApiBaseUrl", "ConnectorScriptUrl" })
    {
        var value = configuration[$"Quiltt:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"Quiltt__{key}", value);
        }
    }

    // SimpleFIN Bridge: same safe-by-default rule. Real bank data only when the AppHost config says so.
    resource = resource.WithEnvironment("SimpleFin__Enabled", configuration["SimpleFin:Enabled"] ?? "false");
    foreach (var key in new[] { "AccessUrl", "HistoryDays", "OverlapDays" })
    {
        var value = configuration[$"SimpleFin:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"SimpleFin__{key}", value);
        }
    }

    // Home/real-estate valuation feed (generic HTTP JSON appraisal feed). Key lives in user-secrets, never in source.
    foreach (var key in new[] { "Enabled", "Name", "UrlTemplate", "ApiKeyHeader", "ApiKey", "ValuePath" })
    {
        var value = configuration[$"AssetFeeds:Http:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"AssetFeeds__Http__{key}", value);
        }
    }

    // RealtyAPI.io (Redfin Estimate). Key in AppHost user-secrets: RealtyApi:ApiKey. When enabled it becomes
    // the monthly home-valuation feed.
    var realtyEnabled = string.Equals(configuration["RealtyApi:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
    resource = resource.WithEnvironment("RealtyApi__Enabled", realtyEnabled ? "true" : "false");
    if (!string.IsNullOrEmpty(configuration["RealtyApi:ApiKey"]))
    {
        resource = resource.WithEnvironment("RealtyApi__ApiKey", configuration["RealtyApi:ApiKey"]!);
    }
    if (realtyEnabled)
    {
        resource = resource.WithEnvironment("AssetValuation__AutoRefresh__FeedName", "realtyapi");
    }

    // Off-site backup (restic -> Backblaze B2 / S3 / sftp). All values live in AppHost user-secrets, never in source:
    //   dotnet user-secrets set "Backup:Restic:Repository"   "b2:BUCKET:flowledger"
    //   dotnet user-secrets set "Backup:Restic:PasswordFile" "C:\secrets\flowledger-restic.pw"
    //   dotnet user-secrets set "Backup:B2:AccountId"  "<application key id>"
    //   dotnet user-secrets set "Backup:B2:AccountKey" "<application key>"
    // restic itself reads B2_ACCOUNT_ID / B2_ACCOUNT_KEY from the environment.
    // Home Assistant alerts: the webhook URL is encrypted at rest with this key (AppHost user-secrets; Api and Worker both need it).
    //   dotnet user-secrets set "HomeAssistant:EncryptionKey" "<base64 of 32 random bytes>"
    foreach (var key in new[] { "EncryptionKey", "Enabled", "CronExpression" })
    {
        var value = configuration[$"HomeAssistant:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"HomeAssistant__{key}", value);
        }
    }

    foreach (var key in new[] { "Enabled", "CronExpression", "Directory", "KeepLocalSnapshots", "DrillAfterBackup" })
    {
        var value = configuration[$"Backup:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"Backup__{key}", value);
        }
    }

    foreach (var key in new[] { "KeepLocalSnapshots", "PremigrateMaxAgeDays", "ResticForget", "ResticKeepDaily", "ResticKeepWeekly", "ResticKeepMonthly" })
    {
        var value = configuration[$"Backup:Retention:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"Backup__Retention__{key}", value);
        }
    }

    foreach (var key in new[] { "Repository", "PasswordFile", "Executable" })
    {
        var value = configuration[$"Backup:Restic:{key}"];
        if (!string.IsNullOrEmpty(value))
        {
            resource = resource.WithEnvironment($"Backup__Restic__{key}", value);
        }
    }

    if (!string.IsNullOrEmpty(configuration["Backup:B2:AccountId"]) && !string.IsNullOrEmpty(configuration["Backup:B2:AccountKey"]))
    {
        resource = resource
            .WithEnvironment("B2_ACCOUNT_ID", configuration["Backup:B2:AccountId"]!)
            .WithEnvironment("B2_ACCOUNT_KEY", configuration["Backup:B2:AccountKey"]!);
    }

    // Tulsa County Assessor (public site, no key). Enabling registers the feed; it becomes the auto-refresh
    // feed only when RealtyAPI is not already selected.
    var tulsaEnabled = string.Equals(configuration["TulsaAssessor:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
    resource = resource.WithEnvironment("TulsaAssessor__Enabled", tulsaEnabled ? "true" : "false");
    if (tulsaEnabled && !realtyEnabled)
    {
        resource = resource.WithEnvironment("AssetValuation__AutoRefresh__FeedName", "tulsa-assessor");
    }
    return resource;
}

// Forwards every non-empty value under one AppHost config section (user-secrets, env vars, appsettings) as the matching environment
// variable (Billing:Stripe:SecretKey becomes Billing__Stripe__SecretKey). Used for the open-signup / tenant-protection sections (#311), so a new
// key in those sections needs no AppHost change. Nothing is forwarded for a section the AppHost config does not define.
static IResourceBuilder<T> WithConfigSection<T>(IResourceBuilder<T> resource, IConfiguration configuration, string section)
    where T : IResourceWithEnvironment
{
    foreach (var child in configuration.GetSection(section).GetChildren())
    {
        resource = WithConfigNode(resource, child);
    }

    return resource;
}

static IResourceBuilder<T> WithConfigNode<T>(IResourceBuilder<T> resource, IConfigurationSection node)
    where T : IResourceWithEnvironment
{
    if (!string.IsNullOrEmpty(node.Value))
    {
        resource = resource.WithEnvironment(node.Path.Replace(":", "__", StringComparison.Ordinal), node.Value);
    }

    foreach (var child in node.GetChildren())
    {
        resource = WithConfigNode(resource, child);
    }

    return resource;
}

// ── Raw provider payload archive ────────────────────────────────────────────
// Real provider data is billable and irreplaceable, so the archive lives OUTSIDE the repo/bin
// at a stable per-user path shared by api and worker. Override with FlowLedger:DataDir.
// Never point this at a temp directory. See docs/adr/0007-raw-payload-retention.md.
var dataDir = builder.Configuration["FlowLedger:DataDir"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".flowledger");
var objectsDir = Path.Combine(dataDir, "objects");
Directory.CreateDirectory(objectsDir);

// ── Application services ────────────────────────────────────────────────────
var api = builder.AddDotnetProject("api", "../FlowLedger.Api/FlowLedger.Api.csproj")
    .WithReference(postgres)
    .WithReference(redis)
    .WaitFor(postgres)
    .WaitFor(redis);

WithMxConfig(api, builder.Configuration);
api.WithEnvironment("ObjectStorage__RootPath", objectsDir);

var web = builder.AddDotnetProject("web", "../FlowLedger.Web/FlowLedger.Web.csproj")
    .WithReference(api)
    .WaitFor(api);

var worker = builder.AddDotnetProject("worker", "../FlowLedger.Worker/FlowLedger.Worker.csproj")
    .WithReference(postgres)
    .WithReference(redis)
    .WaitFor(postgres)
    .WaitFor(redis);

WithMxConfig(worker, builder.Configuration);
worker.WithEnvironment("ObjectStorage__RootPath", objectsDir);

// ── Public sign-up (ADR 0022): OFF unless the AppHost config sets Signup:Mode to Invite or Open ───────────────
// Local accounts live in their OWN database ("identity", never the ledger database) that only the web app references. Nothing is created or
// forwarded while Signup:Mode is unset/Closed, so existing setups are unchanged. Provider credentials live in AppHost user-secrets, for example:
//   dotnet user-secrets set "Signup:Mode" "Open"
//   dotnet user-secrets set "Signup:PublicBaseUrl" "https://app.example.com"
//   dotnet user-secrets set "Auth:External:Google:ClientId" "<client id>"   (and :ClientSecret)
var signupMode = builder.Configuration["Signup:Mode"];
if (!string.IsNullOrWhiteSpace(signupMode) && !string.Equals(signupMode.Trim(), "Closed", StringComparison.OrdinalIgnoreCase))
{
    var identityDb = postgresServer.AddDatabase("identity", builder.Configuration["FlowLedger:IdentityDatabaseName"] ?? "flowledger_identity");
    web.WithReference(identityDb).WaitFor(identityDb);

    // The API only needs to know sign-up is on (it still refuses tenant creation for Closed); the web app decides who is invited.
    api.WithEnvironment("Signup__Mode", signupMode.Trim());
    web.WithEnvironment("Signup__Mode", signupMode.Trim());
    foreach (var key in new[] { "PublicBaseUrl", "BreachCheck" })
    {
        if (!string.IsNullOrEmpty(builder.Configuration[$"Signup:{key}"]))
        {
            web.WithEnvironment($"Signup__{key}", builder.Configuration[$"Signup:{key}"]!);
        }
    }

    foreach (var listKey in new[] { "AllowedEmails", "AllowedEmailDomains" })
    {
        var entries = builder.Configuration.GetSection($"Signup:{listKey}").GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        for (var i = 0; i < entries.Count; i++)
        {
            web.WithEnvironment($"Signup__{listKey}__{i}", entries[i]!);
            api.WithEnvironment($"Signup__{listKey}__{i}", entries[i]!); // the API enforces the same invite list on its own
        }
    }

    foreach (var provider in new[] { "Google", "Facebook", "Microsoft", "Apple", "X" })
    {
        foreach (var key in new[] { "ClientId", "ClientSecret", "TeamId", "KeyId", "PrivateKey" })
        {
            var value = builder.Configuration[$"Auth:External:{provider}:{key}"];
            if (!string.IsNullOrEmpty(value))
            {
                web.WithEnvironment($"Auth__External__{provider}__{key}", value);
            }
        }
    }

    foreach (var key in new[] { "ShowOnHosts__0", "ShowOnHosts__1", "ShowOnHosts__2" })
    {
        var value = builder.Configuration[$"Auth:Oidc:{key.Replace("__", ":", StringComparison.Ordinal)}"];
        if (!string.IsNullOrEmpty(value))
        {
            web.WithEnvironment($"Auth__Oidc__{key}", value);
        }
    }
}

// ── Open-signup stack (#311): tenant directory, billing, tenant protection, setup wizard, account email ───────────────────────────
// All of it is OFF unless the AppHost config says so; with none of these keys set nothing below forwards or creates anything.
//   dotnet user-secrets set "TenantProtection:Directory" "true"          (creates the "directory" database next to the ledger, referenced by api + worker)
//   dotnet user-secrets set "TenantProtection:DirectoryKeyFile" "C:\secrets\flowledger-directory.key"
//   dotnet user-secrets set "Billing:Mode" "Enabled"                     (forwarded to api AND web: both read it)
// Sections forwarded as-is (the key names are the ones the code reads): TenantProtection, TenantEncryption, Setup, Billing (api; Billing:Mode also web),
// Email:Smtp and Signup:Captcha/Throttle (web). Secret values stay in AppHost user-secrets; prefer the *File keys (PasswordFile, DirectoryKeyFile, KekFile).
var directoryOn = string.Equals(builder.Configuration["TenantProtection:Directory"], "true", StringComparison.OrdinalIgnoreCase);
foreach (var svc in new IResourceBuilder<IResourceWithEnvironment>[] { api, worker })
{
    WithConfigSection(svc, builder.Configuration, "TenantProtection");
    WithConfigSection(svc, builder.Configuration, "TenantEncryption");
    WithConfigSection(svc, builder.Configuration, "Setup");
}

WithConfigSection(web, builder.Configuration, "Setup");

// The web host never needs key material: forward only the non-secret TenantProtection switches (the *File variants point at
// Docker secrets and are not secrets themselves); DirectoryKey / Kek style values stay with api and worker.
foreach (var node in builder.Configuration.GetSection("TenantProtection").GetChildren())
{
    var isSecretValue = node.Key.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
        || node.Key.Contains("Kek", StringComparison.OrdinalIgnoreCase)
        || node.Key.Contains("Secret", StringComparison.OrdinalIgnoreCase);
    if (!isSecretValue)
    {
        WithConfigNode(web, node);
    }
}

WithConfigSection(api, builder.Configuration, "Billing");
if (!string.IsNullOrEmpty(builder.Configuration["Billing:Mode"]))
{
    web.WithEnvironment("Billing__Mode", builder.Configuration["Billing:Mode"]!);
}

if (!string.IsNullOrWhiteSpace(signupMode) && !string.Equals(signupMode.Trim(), "Closed", StringComparison.OrdinalIgnoreCase))
{
    WithConfigSection(web, builder.Configuration, "Email:Smtp");
    WithConfigSection(web, builder.Configuration, "Signup:Captcha");
    WithConfigSection(web, builder.Configuration, "Signup:Throttle");
}

// The directory database (its own database; a leaked ledger connection cannot be joined to identities). An explicit
// FlowLedger:ConnectionStrings:directory in the AppHost config wins, which is how a separate directory ROLE is wired (Aspire's container has one superuser).
if (directoryOn && string.IsNullOrEmpty(builder.Configuration["FlowLedger:ConnectionStrings:directory"]))
{
    var directoryDb = postgresServer.AddDatabase("directory", builder.Configuration["FlowLedger:DirectoryDatabaseName"] ?? "flowledger_directory");
    foreach (var svc in new IResourceBuilder<IResourceWithEnvironment>[] { api, worker })
    {
        svc.WithReference(directoryDb);
    }

    api.WaitFor(directoryDb);
    worker.WaitFor(directoryDb);
}

// Explicit connection strings (AppHost user-secrets under FlowLedger:ConnectionStrings:<name>, never the ambient ConnectionStrings), so each role gets its own credentials (ADR 0022/0023): the NOBYPASSRLS runtime role as
// "flowledger", the migration role "flowledger-migrator", "flowledger-migrator-shard-<name>", every ledger shard "flowledger-shard-<name>", the
// directory, and the identity store (web only). Role creation is the operator's (deploy/open-signup/init-db.sh creates them in a compose Postgres).
foreach (var entry in builder.Configuration.GetSection("FlowLedger:ConnectionStrings").GetChildren())
{
    if (string.IsNullOrWhiteSpace(entry.Value))
    {
        continue;
    }

    var name = entry.Key;
    var ledgerSide = name is "flowledger" or "directory"
        || name.StartsWith("flowledger-migrator", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("flowledger-shard-", StringComparison.OrdinalIgnoreCase);
    if (name.StartsWith("flowledger-drill", StringComparison.OrdinalIgnoreCase))
    {
        // The privileged restore-drill roles (CREATEDB, SET session_replication_role) go to the worker only: the scheduled backup is theirs, the api never holds them.
        worker.WithEnvironment($"ConnectionStrings__{name}", entry.Value);
    }
    else if (ledgerSide)
    {
        api.WithEnvironment($"ConnectionStrings__{name}", entry.Value);
        worker.WithEnvironment($"ConnectionStrings__{name}", entry.Value);
    }
    else if (name is "identity")
    {
        web.WithEnvironment($"ConnectionStrings__{name}", entry.Value);
    }
}

// Tenancy (multi-user / multi-login): forwarded to every service that resolves identities or fans out over tenants,
// so they all agree on which tenant is the legacy household and who owns it. Pin LegacyTenantId explicitly so a
// Worker:TenantId override can never change which tenant the owner's logins adopt.
foreach (var svc in new IResourceBuilder<IResourceWithEnvironment>[] { api, worker })
{
    svc.WithEnvironment("Tenancy__LegacyTenantId", builder.Configuration["Tenancy:LegacyTenantId"] ?? "00000000-0000-0000-0000-000000000001");
    foreach (var key in new[] { "LegacyOwnerEmail", "LegacyOwnerSubject", "LegacyOwnerIssuer", "AutoLinkVerifiedEmail", "TrustUnverifiedEmail" })
    {
        if (!string.IsNullOrEmpty(builder.Configuration[$"Tenancy:{key}"]))
        {
            svc.WithEnvironment($"Tenancy__{key}", builder.Configuration[$"Tenancy:{key}"]!);
        }
    }
}

// Multi-user stacks: refuse (401) any API call without a valid X-Tenant-Id instead of falling back to the household tenant.
// Only enable together with OIDC sign-in; with sign-in off the Web app sends no tenant header.
if (string.Equals(builder.Configuration["Tenancy:RequireTenantHeader"], "true", StringComparison.OrdinalIgnoreCase))
{
    api.WithEnvironment("Tenancy__RequireTenantHeader", "true");
}

// Optional hardening: a second secret (user-secret Api:TenantSigningKey, different from Api:Key) so the API only honours a
// tenant that the Web app signed. A leaked API key alone then cannot act as another tenant.
if (!string.IsNullOrEmpty(builder.Configuration["Api:TenantSigningKey"]))
{
    if (builder.Configuration["Api:TenantSigningKey"]!.Length < 32)
    {
        throw new InvalidOperationException("Api:TenantSigningKey must be at least 32 characters (e.g. `openssl rand -hex 32`).");
    }

    api.WithEnvironment("Api__TenantSigningKey", builder.Configuration["Api:TenantSigningKey"]!);
    web.WithEnvironment("Api__TenantSigningKey", builder.Configuration["Api:TenantSigningKey"]!);
}

// Optional: point the worker at a dedicated tenant (e.g. an MX-sandbox tenant) so sandbox data never
// blends with the simulated demo tenant. API callers select the same tenant via X-Tenant-Id.
if (!string.IsNullOrEmpty(builder.Configuration["FlowLedger:WorkerTenantId"]))
{
    worker.WithEnvironment("Worker__TenantId", builder.Configuration["FlowLedger:WorkerTenantId"]!);
}

// Force unoptimized JIT on debugged service processes so the Rider/Aspire debugger can read locals.
// Without this the CLR runs ReadyToRun/tiered code and throws CORDBG_E_IL_VAR_NOT_AVAILABLE (0x80131304).
// IsRunMode is true only for local run/debug — never during publish or CI.
if (builder.ExecutionContext.IsRunMode)
{
    foreach (var svc in new[] { api, web, worker })
    {
        svc.WithEnvironment("DOTNET_TieredCompilation", "0")
           .WithEnvironment("DOTNET_ReadyToRun", "0")
           .WithEnvironment("DOTNET_TieredPGO", "0");
    }
}

builder.Build().Run();
