# Public sign-up: local accounts and social providers (ADR 0022)

Off by default. With `Signup:Mode` unset (or `Closed`) nothing here exists: no identity database, no extra routes, and the default
challenge still redirects straight to your OIDC provider (Authentik), exactly as before.

## Turn it on

| Setting (env var form) | Meaning |
|---|---|
| `Signup:Mode` (`Signup__Mode`) | `Closed` (default), `Invite` or `Open`. Set it on the **web and api** services. This is not `Auth:SignUp:Mode`, which only governs OIDC tenant creation. |
| `Signup:PublicBaseUrl` | Required outside Development. Origin used in confirmation and reset links, never the request Host header. |
| `Signup:AllowedEmails`, `Signup:AllowedEmailDomains` | Invite mode: who may create a tenant. Enforced by the web app and again by the API, against a **verified** email only. |
| `Signup:BreachCheck` | Default `true`: new passwords are checked against Have I Been Pwned (k-anonymity range API; only a 5 character hash prefix is sent; an outage fails open). |
| `ConnectionStrings:identity` | Required. A **separate** database or schema for credentials. Startup fails if it equals `ConnectionStrings:flowledger`. The migration runs at startup. |
| `Auth:Oidc:ShowOnHosts` | Hosts (no port) on which the OIDC button and `/auth/oidc` exist, for example your LAN domain. Empty means every host (today's behaviour). |

Outside Development an `IAccountEmailSender` that really sends mail must be registered; with only the built-in logging stub the host refuses to
start. The stub writes confirmation and reset links to the log in Development only.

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

## Behaviour worth knowing

* Local accounts: email + password, lockout after 5 failures for 15 minutes (it blocks new sign-ins only, never ends a live session), 10 character
  minimum, breached passwords refused. Registration collects only the email: the password is chosen after opening the emailed link, so whoever typed an
  address into the form never holds a credential for it, and an unconfirmed account cannot sign in. Register, forgot-password and login answer
  identically whether or not the address exists; re-registering an unconfirmed address only resends a link.
* `Tenancy:TrustUnverifiedEmail=true` is refused while `Signup:Mode` is on (social providers return emails they did not verify).
* A password reset or change ends every earlier local session (the cookie carries the account's security stamp).
* Not built yet: CAPTCHA (Turnstile hook), TOTP/passkeys, a real email sender, per-account rate limiting beyond lockout (there is a per-IP limit of 20
  requests a minute on the account endpoints).
