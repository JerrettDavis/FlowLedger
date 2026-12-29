# Public sign-up: local accounts and social providers (ADR 0022)

Off by default. With `Signup:Mode` unset (or `Closed`) nothing here exists: no identity database, no extra routes, and the default
challenge still redirects straight to your OIDC provider (Authentik), exactly as before.

> **Guided setup:** the household owner can do everything below from **Setup** (/setup): it shows the exact redirect URIs to register, verifies SMTP and Turnstile, generates and checks the keys, and only lets sign-up leave Closed once its prerequisites are verified. See [setup-wizard.md](setup-wizard.md).

## Turn it on

| Setting (env var form) | Meaning |
|---|---|
| `Signup:Mode` (`Signup__Mode`) | `Closed` (default), `Invite` or `Open`. Set it on the **web and api** services. This is not `Auth:SignUp:Mode`, which only governs OIDC tenant creation. |
| `Signup:PublicBaseUrl` | Required outside Development. Origin used in confirmation and reset links, never the request Host header. |
| `Signup:AllowedEmails`, `Signup:AllowedEmailDomains` | Invite mode: who may create a tenant. Enforced by the web app and again by the API, against a **verified** email only. |
| `Signup:BreachCheck` | Default `true`: new passwords are checked against Have I Been Pwned (k-anonymity range API; only a 5 character hash prefix is sent; an outage fails open). |
| `ConnectionStrings:identity` | Required. A **separate** database or schema for credentials. Startup fails if it equals `ConnectionStrings:flowledger`. The migration runs at startup. |
| `Auth:Oidc:ShowOnHosts` | Hosts (no port) on which the OIDC button and `/auth/oidc` exist, for example your LAN domain. Empty means every host (today's behaviour). |

Outside Development a sender that really sends mail is required; with only the built-in logging stub the host refuses to start. The stub writes
confirmation and reset links to the log in Development only. Configure SMTP (next section) to satisfy that check.

## Email (SMTP)

Setting `Email:Smtp:Host` switches the account emails (confirm, reset) to a real SMTP sender (MailKit). Nothing is sent, and nothing changes, while it is unset.

| Setting (env var form) | Meaning |
|---|---|
| `Email:Smtp:Host` (`Email__Smtp__Host`) | SMTP server. Setting it turns the sender on. |
| `Email:Smtp:Port` | Default `587` (STARTTLS). `465` uses implicit TLS. |
| `Email:Smtp:StartTls` | Default `true`. `false` is accepted only without credentials (a local relay) or on port 465. |
| `Email:Smtp:UserName`, `Password` or `PasswordFile` | Credentials. Prefer `PasswordFile` (a mounted Docker/Kubernetes secret) over putting the password in an env var. |
| `Email:Smtp:FromAddress`, `FromName` | Sender address (required) and display name (default `FlowLedger`). |
| `Email:Smtp:QueueCapacity` (256), `MaxAttempts` (4), `RetryBaseDelaySeconds` (5, doubles each retry), `TimeoutSeconds` (30) | Background delivery tuning. |

The settings are validated at startup and a bad value stops the host with a message that never contains the password. A request never waits for SMTP: the
email goes onto a bounded in-memory queue and a background worker sends it, retrying with a doubling delay. After the last attempt (or when the queue is
full) the email is dropped and a warning with only the kind and user id is logged: never the address, the link, or a credential. Because the visitor's
answer does not depend on delivery, a mail outage cannot be used to tell whether an address has an account; the cost is that a lost email is simply
requested again. The queue is per instance and lost on restart.

### Durable outbox (optional)

`Email:Smtp:DurableOutbox=true` replaces the in-memory queue with a table in the identity database (`identity.email_outbox`), so a restart loses nothing and
several instances share the work. Default off; with it off nothing above changes.

| Setting | Meaning |
|---|---|
| `Email:Smtp:DurableOutbox` | `false` (default) keeps the in-memory queue. `true` uses the database outbox (the migration runs with the identity store at startup). |
| `Email:Smtp:OutboxPollSeconds` (5), `OutboxRetentionDays` (7) | How often an idle worker looks for due mail, and how long finished rows (without their body) are kept. `MaxAttempts`, `RetryBaseDelaySeconds` and `TimeoutSeconds` apply as above. |

* Each instance runs a worker. A row is claimed with an optimistic token, so two instances never send the same email; a worker that dies mid-send leaves a
  claim that lapses and the email is retried. Failed sends back off with the same doubling delay; after `MaxAttempts` (or 24 hours) a row is dead.
* The row holds the recipient and the emailed link, which is a live credential: it is stored **encrypted with the data-protection key ring** and wiped as
  soon as the row is sent or dead. **All instances must share `DataProtection:KeyPath`.** An instance that cannot decrypt a row leaves it for one that can
  (a warning names the setting) and it expires after 24 hours.
* Logs and the `last_error` column carry only the kind, user id and exception type: never the address, the link or a server message.
* If the database write itself fails the request is answered exactly as before (no enumeration) and the failure is logged.

## Abuse controls

| Setting | Meaning |
|---|---|
| `Signup:Throttle:PerAddressPerHour` | Default `5`. Confirmation and reset emails any one recipient address can receive per hour, from any client. `0` disables. |
| `Signup:Throttle:PerIpAddressPerHour` | Default `3`. Emails per (client IP, recipient address) pair per hour, so one client cannot spend the whole address budget. `0` disables. |
| `Signup:Throttle:Store` | `Memory` (default) keeps the counts in each instance's memory. `Database` keeps them in the identity database (`identity.signup_throttle_hits`, created by the migration that runs with the identity store at startup), so every instance counts against one limit. Anything else fails startup. |
| `Signup:Captcha:Provider` | `none` (default) or `turnstile` (Cloudflare Turnstile). |
| `Signup:Captcha:SiteKey`, `SecretKey` or `SecretKeyFile` | Turnstile keys, required (and validated at startup) when the provider is `turnstile`. |
| `Signup:Captcha:OnLogin` | Default `false`. When `true` (and the provider is `turnstile`) the sign-in form also carries the widget and the token is verified before the password is checked. Passkey and second-factor steps are unaffected. |

A throttled request is answered exactly like an accepted one (same page, same status): it only suppresses the email, so the limit cannot be used to
probe addresses. The windows slide over one hour, are keyed by a hash (neither addresses nor IPs are stored). With the default `Memory` store they are kept per instance, so N instances allow N times the limit and a restart forgets them; set `Signup:Throttle:Store=Database` behind more than one instance. The database store checks and records inside one transaction (on Postgres under a per-key advisory lock), prunes expired rows as it goes, and fails closed: if the identity database cannot be reached the email is withheld and the visitor still sees the normal answer. Instances compare against their own clocks, so keep them NTP-synced. Behind a proxy, enable forwarded headers so the
client IP is the visitor's.

With Turnstile on, the register and forgot-password forms show the widget and the server verifies the token with Cloudflare before doing anything else;
a missing, invalid or unverifiable token (including a Cloudflare outage: it fails closed) gets a 400 with "Please complete the verification". Those two
pages additionally allow `https://challenges.cloudflare.com` in their Content-Security-Policy; no other page does. Login is not CAPTCHA-protected
(lockout and the per-IP limit cover it).

Signed-in local users can change their password at `/auth/change-password`: it needs the current password (a wrong one counts towards lockout), applies
the same length and breach checks, rotates the security stamp (ending every other session), and signs the user out to sign in again. Sessions from OIDC
or a social provider have no local password, so the page does not exist for them.

## Social providers

A provider is enabled only when its credentials are present. Nothing is registered for you.

| Provider | Settings | Callback path |
|---|---|---|
| Google | `Auth:External:Google:ClientId`, `ClientSecret` | `/signin-google` |
| Facebook | `Auth:External:Facebook:ClientId` (app id), `ClientSecret` | `/signin-facebook` |
| Microsoft | `Auth:External:Microsoft:ClientId`, `ClientSecret` | `/signin-microsoft` |
| Apple | `ClientId` (Services ID) and either `ClientSecret` (a pre-made JWT) or `TeamId`, `KeyId`, `PrivateKey` (PEM; the secret is generated) | `/signin-apple` |
| X | `Auth:External:X:ClientId`, `ClientSecret` (OAuth 2.0, X API v2) | `/signin-twitter` |

Only Google and Apple verify email; Facebook, Microsoft and X emails are always treated as unverified, so they never auto-link to an existing
account and never satisfy an invite list. Each provider's issuer string (`google`, `facebook`, `microsoft`, `apple`, `x`, and `flowledger-local` for
local accounts) is a permanent mapping key.

## Second factor: authenticator app (TOTP)

Off by default. `Signup:Mfa:Totp=true` lets a signed-in local account enrol an authenticator app at `/auth/security` (secret shown as a setup key and an
`otpauth://` link; there is no QR code, so nothing extra is shipped to the page). `Signup:Mfa:Issuer` (default `FlowLedger`) is the name the app shows.

* Enrolment needs the current password plus a valid code, and returns 10 single-use recovery codes, shown once. Turning it off needs the password and a
  code (or a recovery code). Both rotate the account's security stamp; the current session is re-issued, every other session ends.
* The switch gates **enrolment only**. An account that has a second factor is challenged at every local sign-in even if the switch is later turned off,
  so flipping it can never silently downgrade an enrolled account. Social and OIDC logins are not affected (their provider owns that factor).
* A wrong code (or recovery code) counts towards the same lockout as a wrong password (5 failures, 15 minutes). The step between password and code is an
  encrypted, 5 minute ticket bound to the account's security stamp; it is not a session.
* The authenticator secret and the recovery codes live in the identity store's `user_tokens` table, unencrypted at rest,
  like the rest of that store: protect the identity database accordingly (ADR 0023). A code is not marked used inside its 30 second window, so a code
  observed in transit could be replayed once within that window; it still needs the password.

## Passkeys (WebAuthn)

Off by default. `Signup:Mfa:Passkeys=true` lets a signed-in local account register passkeys at `/auth/security` and adds a "Sign in with a passkey" button to
the login page. It needs `Signup:PublicBaseUrl`: the passkey's relying party ID is that origin's host and a sign-in is accepted only from exactly that
origin, never from the request `Host` header. Changing the public host later orphans every registered passkey.

* A passkey is created with **user verification required** (PIN, biometric or device lock), so signing in with one counts as password **and** second factor:
  it does not ask for the authenticator-app code. (Decision for the owner: if you would rather make passkeys a first factor only, say so and the
  sign-in will ask for the TOTP code as well.)
* Adding or removing a passkey needs the current password (a stolen session cannot plant a credential that outlives it); a wrong one counts towards lockout.
  A locked-out or unconfirmed account cannot sign in with a passkey. Up to 20 passkeys per account.
* The browser half is one same-origin file, `/auth/passkey.js` (the content security policy still forbids inline script). It uses the browser's own WebAuthn
  JSON helpers, so it needs a current browser (Chrome 129+, Safari 18.4+, Firefox 119+); the button hides itself otherwise and passwords keep working.
* The server verifies registrations and sign-ins with ASP.NET Core Identity's passkey handler; the challenge state travels in a 5 minute, encrypted,
  HttpOnly cookie. Credentials live in the new `identity.user_passkeys` table (migration `AddPasskeys`, applied with the identity store at startup).
* Passkey routes exist only with the switch on; turning it off later leaves registered passkeys in the table, unused, and password sign-in unchanged.

## Behaviour worth knowing

* Local accounts: email + password, lockout after 5 failures for 15 minutes (it blocks new sign-ins only, never ends a live session), 10 character
  minimum, breached passwords refused. Registration collects only the email: the password is chosen after opening the emailed link, so whoever typed an
  address into the form never holds a credential for it, and an unconfirmed account cannot sign in. Register, forgot-password and login answer
  identically whether or not the address exists; re-registering an unconfirmed address only resends a link.
* `Tenancy:TrustUnverifiedEmail=true` is refused while `Signup:Mode` is on (social providers return emails they did not verify).
* A password reset or change ends every earlier local session (the cookie carries the account's security stamp).
* Not built yet: a shared (multi-instance) throttle store. Besides lockout and the email throttle there is a per-IP limit of 20 requests a
  minute on the account endpoints.

* Privacy Policy and Terms of Service pages, their links and the self-service data export are covered in [legal pages, data export and retention](legal-and-data-lifecycle.md).
