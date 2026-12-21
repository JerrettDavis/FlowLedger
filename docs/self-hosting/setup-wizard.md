# Operator setup wizard (`/setup`)

A guided, resumable way to configure the things a public or paid installation needs: Stripe, SMTP, social sign-in, Turnstile, Quiltt / SimpleFIN / MX
credentials, the encryption and directory keys, the public address, and the Sign-up and Billing modes (issue #297). It shows exactly what to register at
each provider (redirect URIs, webhook URL, dashboard links), checks what you entered with read-only calls, and refuses to switch a mode on until the
steps it depends on are verified.

It is for the **household owner (the operator) only**. There is no new admin role: every `/api/setup` route uses the same household policy as
`/api/data` (any other tenant gets 403 before anything runs), the page and its Settings link are hidden from everyone else, and the whole feature can be
switched off with `Setup__Enabled=false` (the routes then answer 404).

**Not sure what to do next?** Open the **onboarding hub** (`/setup/hub`, linked from the top of `/setup` and from the dashboard prompt). It lists every step and
each pre-flight rehearsal in dependency order, shows for each one whether it is verified, in progress, failed (needs attention), blocked (and by what) or not
started, marks the optional ones, and has one button for the next thing to do. It is a view over the same data as the wizard (`GET /api/setup/hub`): it
decides nothing the wizard does not. The order it recommends: the required steps top to bottom, then the rehearsals (recommended, never required), then Go live.
Every operator workflow, with its command and document, is in [runbook-index.md](runbook-index.md).

## Steps

| Step | What it does | Verification (read-only) |
|---|---|---|
| Public address | `Signup:PublicBaseUrl`; every redirect URI and the webhook URL below are built from it | origin only, https outside Development |
| Encryption and directory keys | generate `Secrets:EncryptionKey`, `Api:TenantSigningKey`, `TenantProtection:DirectoryKey`, `TenantEncryption:Kek`; backup confirmation | keys present and well formed, host key matches the generated fingerprint, directory database distinct from the ledger, database role report |
| Email (SMTP) | `Email:Smtp:*` | connect, TLS, authenticate; **no mail is sent** by Verify. Separate actions: send a test email, check SPF/DKIM/DMARC (below) |
| Turnstile | `Signup:Captcha:*` | asks Cloudflare whether the secret is real, with a dummy token |
| Google, Facebook, Microsoft, Apple, X | client id and secret; shows the redirect URI to register and a link to each console | credentials present (Apple: secret or team/key/private key); no provider call |
| Stripe | secret key, webhook signing secret (or let the wizard create the endpoint and capture it), checkout and portal return URLs, price ids (base, connectivity, add-ons), the webhook URL to register ({PublicBaseUrl}/api/billing/stripe/webhook), dashboard deep links | retrieves the account and every price (GET only); checks mode, archived, one-time prices |
| Quiltt | `Quiltt:*` credentials | presence only: Quiltt has no read-only credential check (minting a session creates a profile); test the connector on the Connectors page |
| SimpleFIN | `SimpleFin:AccessUrl` | https access URL with credentials, then one read-only `GET /accounts?balances-only=1` (the Bridge limits daily requests, so do not verify repeatedly) |
| MX | `Mx:*` credentials | one read-only `GET /users?records_per_page=1` against the sandbox or production host chosen on the step; nothing is created |
| Go live | `Signup:Mode` (Closed, Invite, Open) and `Billing:Mode` (Disabled, Enabled) | readiness gate, below |

**Create it in Stripe for me.** The Stripe step can build the Stripe side from your billing catalogue (`Billing:BasePlan`, `Billing:AddOns`, `Billing:Packages`,
`Billing:Connectivity`) instead of you clicking through the dashboard (#338). Save the secret key, then press **Preview (dry run)**: it reads Stripe and lists
what it would create, and changes nothing. **Create in Stripe** then:

* creates one product and one monthly price per sellable item (currency `usd`, or `Setup:Stripe:Currency`), found again next time by the price lookup key
  `flowledger_{item}_monthly` (products and the portal configuration by metadata), so running it twice creates nothing twice;
* creates the webhook endpoint `{PublicBaseUrl}/api/billing/stripe/webhook` for the six events the billing code handles, and stores its signing secret
  straight into the wizard's sealed store (Stripe shows it only at creation; it is never returned by any API);
* creates or updates the customer portal configuration (invoice history, payment method, cancel at period end, return to `Billing:Stripe:PortalReturnUrl`
  or `{PublicBaseUrl}/settings`);
* saves the price ids into the step's fields, then runs the normal verify.

Rules: a live key still needs the `USE LIVE KEYS` confirmation; applying needs `Secrets:EncryptionKey` (a dry run does not); a price that exists but differs
from the catalogue is reused with a warning (Stripe prices are immutable and subscribers keep theirs: archive it in the dashboard and run again to create the
replacement); an endpoint that already exists but whose secret is not saved here is reported, and "replace the webhook" deletes and recreates it; a value
set by the environment is never overwritten (the result says which one to update). A restricted key needs write access to Products, Prices, Webhook
Endpoints and Customer portal configuration. Tax registration and going live in Stripe stay with you.

**Send a test email, and check SPF, DKIM and DMARC.** The Email (SMTP) step has two extra actions (#338), both on request and neither changing the step's
status (*Verify* stays the connection check and sends nothing):

* **Send test email** sends one real plain-text message through the saved settings to one address you enter. A refused login, TLS problem, refused sender
  or refused recipient comes back with what to fix (many providers only accept a verified sender or domain, and sandboxes only verified recipients).
* **Check DNS** looks up the From address's domain over DNS-over-HTTPS (`Setup:Dns:DohUrl` / `Setup__Dns__DohUrl`, default Cloudflare's resolver; only the
  names being checked leave the server) and reports SPF, DKIM and DMARC, each pass, warn, fail or info, with **copy-paste records** for what is missing:
  an SPF record built from your provider's documented include (Postmark, Amazon SES, Mailgun, SendGrid, Microsoft 365, Google Workspace, Brevo, Mailjet,
  SparkPost, Zoho, Resend are recognised from the SMTP host; an existing record is merged, never replaced blindly; two SPF records are flagged as the error
  they are) and a DMARC record that starts in monitor mode (`p=none`), with the advice to tighten it. **DKIM keys are generated by your email provider**
  (it holds the private half), so FlowLedger cannot write that record: it checks the usual selectors, or the one you enter, and says where to find the
  record if none is published. A From address on a mailbox provider's domain (gmail.com and friends) is called out because no DNS can be fixed for it.

**Stripe test mode first.** Test keys (`sk_test_`, `rk_test_`) work as they are. A live key is refused (on save and on verify, before any call to Stripe)
until you type `USE LIVE KEYS` on the Stripe step; you can withdraw that at any time. The step shows Test mode or Live mode from the key's prefix.

**Keys are shown once.** *Generate* returns the key in that one response (`Cache-Control: no-store`) with a download link and a copy button. FlowLedger
stores only a short fingerprint (the first four bytes of its SHA-256), never the key: a key that protects the database must not live in it. You confirm
you saved it ("I saved this key somewhere safe"), set it in the environment, restart, and the keys check compares the fingerprint with what the host
holds. A key that already exists on the host, or that was generated and confirmed, is never regenerated from the wizard (that would strand what it
protects); rotation follows the existing procedure (`Secrets:EncryptionKeyPrevious`, then `POST /api/data/reencrypt-secrets`; the wizard's own sealed
values are re-sealed by the same job).

## Pre-flight rehearsals (the **Pre-flight rehearsals** step)

One optional step in the **Go live** group (it never gates a mode; it needs the Keys step) that walks you through the four rehearsals the open sign-up
rollout asks for ([open-signup-rollout.md](open-signup-rollout.md), Stage 0), in dependency order. Each stage shows its stored result (not run, passed,
failed, or not applicable), when it last ran and one line of detail, and has its action in place. Only non-secret flags are stored
(`setup:flag:rehearsal:{stage}:*`: status, UTC date, a one-line detail, key ids).

1. **Key escrow (KEK).** Paste the key from your escrow copy (the file or vault entry you saved, not the wizard) and, optionally, the directory key. The server
   proves the KEK the same way `--kek-escrow verify` does: the pasted key must equal the running KEK id **and** unwrap every wrapped data key by itself.
   The directory key is compared by key id with the configured one. Pasted keys are checked in memory and discarded: never stored, logged, audited or sent
   back (the audit trail records only that the action ran). The stage also lists whether `Secrets:EncryptionKey` and `Api:TenantSigningKey` were escrow-confirmed
   in this wizard (advisory: keys you supplied yourself are never confirmed here) and reminds you to escrow `DataAdmin:Key` too, which is not a generated key
   and cannot be proved. A proof is tied to the KEK id it proved: after a rotation the stage turns to failed until you prove the new key. With column encryption
   and the directory off there is no KEK: the stage stays *not run*, it cannot be proved, and duplicate-tenant removal is refused until a KEK is configured, escrowed and proven.
   The action routes (prove, and the duplicate-tenant check, snapshot and removal) sit behind the same data-administration gate as `backup-now` and offboarding
   (`DataAdmin:Key` sent as `X-Admin-Token`, which the web app does for these routes, or a direct loopback call in Development).
2. **Duplicate tenant (ADR 0014).** *Check* is read-only (tenants, logins, data volume, mirrored pairs and how many rows match against the 735 the ADR
   recorded, plus a recommendation); *Take a verified snapshot* runs the same code as `backup-now` (snapshot plus restore drill); *Remove tenant* erases one detected
   duplicate only after you type its exact confirmation token. Removal is refused (nothing changes) unless a KEK is configured and the key escrow stage has passed, the tenant is still part of a detected mirrored pair, is not the household tenant, and a verified backup finished in the last 60 minutes.
   This covers the **primary shard only**; tenants on other shards are not checked or removed. The CLI (`--duplicate-tenant-cleanup`) keeps working and
   does the same thing.
3. **Stripe (test mode).** Status comes from the Stripe step (verified) and the result of *Create the Stripe setup* (this stage runs the existing
   `/api/setup/stripe/provision`: *Preview* is a dry run, *Create* applies it and saves the price ids and the webhook secret, sealed). It is test mode: switching
   to live keys and registering for Stripe Tax stay manual in the Stripe dashboard.
4. **Email (SMTP).** Status comes from the Email step (verified) and the last test email (`/api/setup/smtp/test-send`); the DNS check (SPF, DKIM, DMARC) result and
   date are shown beside it but do not gate the stage. Both results are now stored (status, date, one line; never the recipient or the password).

Nothing here was run against real Stripe, a real mail server or production by the people who wrote it: the first real run is yours.

## After go-live: roles for the people you invite

Once sign-up is open the people who join are tenants of their own; people they link to their account (a spouse, an accountant) can be given a role
(`Tenancy__Roles__Enabled=true` on the API and the Web app, see [multi-user-auth.md](multi-user-auth.md)). The wizard does not set it: it is a separate,
reversible switch, but the **Tenant roles** step shows whether this API is enforcing it. Suggested order: finish the steps above, deploy, switch roles on, then confirm on **Linked logins** that your own login shows as
**owner** before inviting anyone. The setup wizard itself stays household-operator only; roles do not give anyone `/setup`.

## Readiness gate

| To switch on | Needs verified |
|---|---|
| Sign-up `Invite` | Public address, Keys, SMTP |
| Sign-up `Open` | the above plus Turnstile |
| Billing `Enabled` | Public address, Keys, Stripe, and the billing configuration (including the values you saved since the API started) must pass `BillingOptionsValidator` plus the B2 requirement `TenantProtection:Directory=true` (billing tables live in the directory store); an invalid Enabled configuration stops the API from starting, so the wizard checks first |

`Closed` and `Disabled` are always accepted: they are the way back. Changing any value on a step returns that step to "in progress" (it is unverified
again) until you verify it.

## What `/ready` says about the wizard

`GET /ready` (anonymous, plain-text status by default) gains a `setup-wizard` check for callers that send `Accept: application/json`: `incompleteCount` and
`optionalIncompleteCount` and, when a mode is blocked, `modeBlockerCount` (integers only: the count of **required** steps not yet verified and of optional ones open). Step names stay on the household-only hub. It carries
no value, key, URL or error message. It is never `Unhealthy`, so an open step never changes the HTTP status. It is `Degraded` (still HTTP 200) only when a mode is
switched on in the API's environment (`Signup:Mode` `Invite` or `Open`, `Billing:Mode` `Enabled`) without the verified steps the readiness gate above requires
for it, and only once any wizard step has recorded progress: an installation configured purely through environment variables never touches the wizard, so
its empty state says nothing. Optional steps never affect the status, and a wizard switched off with `Setup:Enabled=false` reports nothing. The answer is cached for
`Health:CacheSeconds` like the other readiness checks.

## Where values live, and what applies when

Persisted state is host-wide (not tenant data): table `setup_steps` (status, last verified, last error, no secrets) and `setup_values` (one row per
configuration key). A secret is sealed with SecretBox v2 under `Secrets:EncryptionKey` (or the legacy Integrations/Home Assistant key, like every other
stored secret), bound to its key name; with no key configured the wizard **refuses to store secrets** and tells you to generate one first. Secrets are
never returned by any API (a field comes back as "set" or not), never logged, never in audit rows (audit records the action and the route, not the
body), and the verify messages are masked before they are stored or returned. The tables are part of every snapshot and backup, like the integration
secrets; they are listed as host-wide in `HostWideEntities`.

**Precedence, lowest to highest:** `appsettings.json`, `appsettings.{env}.json`, **wizard values**, user secrets, environment variables, command line,
`appsettings.{env}.local.json`. So an environment variable or secret always wins, and the wizard shows that field as **locked by environment**
(and refuses to save it). An appsettings default does not lock a field.

**Apply once, at startup.** The API reads the saved values when it starts (an `IConfigurationProvider` inserted above the appsettings files, reading
the table with a 3 second timeout; a database that is down or not migrated yet gives an empty source, never an exception). There is no hot reload:
a field saved after the API started shows "restart needed". Only fields whose consumer is the API alone are applied this way:

| Applied by the API on restart (`Apply = api`) | Stored for verification and hand-off only (`Apply = environment`) |
|---|---|
| `Billing:Stripe:*`, `Billing:BasePlan/Connectivity:PriceId`, add-on prices (written to `Billing:AddOns:{n}:PriceId` by add-on id), `Billing:Mode` | everything else: `Signup:*`, `Email:Smtp:*`, `Auth:External:*`, `Signup:Captcha:*`, Quiltt / SimpleFIN / MX, keys |

The second column is read by the **web** host (which has no ledger database connection) or by several hosts at once (api + worker + web). Feeding
them to only one host would leave the hosts disagreeing (for example the API requiring signed tenant assertions while the web host does not sign), so
the wizard does not do that: it stores them, verifies them, and shows an "environment variables" block to paste into your compose file or secret store.
Treat the sign-up mode the same way: the gate protects the wizard's own switch; the environment is still authoritative.

**Accepted current behaviour (#312 item 1).** The environment hand-off is the decided design for now, not a gap awaiting a fix: the web host does not read the ledger database, so the wizard does not feed it values. A shared settings store that every host reads would be a product decision (it changes where secrets live and how hosts agree) and is deliberately not built. Until that is revisited, copy the "environment variables" block into each host's environment and restart it.

**Recovery.** If a saved value ever keeps the API from starting: set `Setup__IgnorePersisted=true` (the source is skipped), or override the one value
in the environment (for billing, `Billing__Mode=Disabled`).

## Endpoints

All under `/api/setup`, all household-only, rate limited; mutations are audited (`setup.save`, `setup.verify`, `setup.confirm_live`, `setup.provision_stripe`, `setup.test_email`, `setup.check_email_dns`,
`setup.generate_key`, `setup.confirm_key_backup`, `setup.set_mode`, `setup.rehearsal_escrow`, `setup.rehearsal_duplicates_detect`, `setup.rehearsal_duplicates_snapshot`,
`setup.rehearsal_duplicates_remove`).

| Route | Purpose |
|---|---|
| `GET /api/setup` | every step, field state, gates |
| `GET /api/setup/steps/{id}` | one step |
| `PUT /api/setup/steps/{id}` | save `{ "values": { "field": "value" } }` (null keeps, empty string clears) |
| `POST /api/setup/steps/{id}/verify` | run the step's read-only check |
| `POST /api/setup/steps/{id}/live-check` | the read-only provider check for Turnstile, SimpleFIN, MX, Quiltt and the social steps; keeps a dated, non-secret result (audited as `setup.live_check`) |
| `POST /api/setup/stripe/provision` | `{ "dryRun": true, "replaceWebhook": false }` (dry run is the default): create products, prices, webhook endpoint and portal configuration from the billing catalogue |
| `POST /api/setup/smtp/test-send` | `{ "to": "you@example.com" }`: send one real test message through the saved SMTP settings |
| `POST /api/setup/smtp/dns-check` | `{ "dkimSelector": "selector1" }` (optional): SPF, DKIM and DMARC report with copy-paste records |
| `POST /api/setup/stripe/live-confirmation` | `{ "confirmed": true, "phrase": "USE LIVE KEYS" }` |
| `POST /api/setup/keys/{purpose}/generate`, `.../confirm-backup` | generate (once) and confirm the backup by key id |
| `GET /api/setup/hub` | the onboarding hub: every step and rehearsal in order, status, blockers, the next action (`no-store`) |
| `GET /api/setup/rehearsals` | the four pre-flight rehearsals with their stored results (`no-store`) |
| `POST /api/setup/rehearsals/escrow/prove` | `{ "kek": "...", "directoryKey": "..." }` (directory key optional): prove the pasted escrow copies; nothing pasted is stored, logged or returned |
| `POST /api/setup/rehearsals/duplicates/detect`, `.../snapshot` | read-only duplicate-tenant check; verified snapshot and restore drill |
| `POST /api/setup/rehearsals/duplicates/remove` | `{ "tenantId": "...", "confirmation": "remove-..." }`: erase one detected duplicate (gated, see above) |
| `PUT /api/setup/mode` | `{ "signupMode": "Invite", "billingMode": "Enabled" }` behind the gate |

## Adding a step

Add one `SetupStepDefinition` to `SetupRegistry` (fields with their configuration key, help text, links, an optional display such as a redirect URI, a
verifier id) and, if it needs a check that is not a presence test, an `ISetupVerifier` registered in `AddApplication`. The store, API and page are
generic over the registry. Probes (Stripe, SMTP, Turnstile, database role) sit behind ports so tests use fakes: nothing in the test suite can reach a
provider, and no test contains a real key.

## Limits today

* Stripe: *Verify* only reads. Creating products, prices, the webhook and the portal configuration is the separate, dry-run-first "Create in Stripe for me" action above; Stripe Tax registration, account activation and the live-mode switch remain in the Stripe dashboard.
* The web host does not read wizard values (see above). A future change could let it fetch them over the existing signed API channel.
* Live provider checks (**Run live check** on Turnstile, SimpleFIN, MX, Quiltt and each social step, `POST /api/setup/steps/{id}/live-check`; plain Verify runs the same check). All read-only, none needs a user login, none puts a credential in a log or a response. Each result is kept as non-secret flags `setup:flag:livecheck:{step}:status|date|detail|checks` and returned on the step view as `liveCheck` (`notrun`, `passed`, `failed`, the date and the per-line checks).
  * Social sign-in: fetches the provider's public OIDC discovery document (Google, Microsoft, Apple; Facebook and X publish none) and checks the issuer and endpoints, validates the redirect URI shown on the step against the public base URL rules (https outside Development, no localhost or bare IP, Apple needs https on a domain), checks the client id and secret shape, and for Apple generates the ES256 client-secret JWT from team id, key id and private key and reads it back (or parses a supplied one: audience, subject, team, key id, expiry within six months). **Only the provider can prove that the redirect URI is registered and that the secret matches the client id**; the result says so as a note. Try the sign-in button once.
  * SimpleFIN and MX: one read-only call each (10 to 15 second timeout, credentials only in the Authorization header). Quiltt: value shape plus one anonymous request that proves the Quiltt API is reachable; Quiltt has no read-only credential check (the only call that takes the server key mints a session and creates a profile), so the key is proved by connecting an account. Turnstile: asks Cloudflare's siteverify whether the secret is recognised (dummy token); tests use Cloudflare's documented always-pass test secret only.
* The dashboard shows household owners a short onboarding prompt linking to /setup and to the onboarding hub (/setup/hub) while required steps remain unverified.
