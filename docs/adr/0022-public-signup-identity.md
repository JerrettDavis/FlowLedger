# ADR 0022 — Public sign-up: local accounts + social providers (Authentik stays internal)

Status: Proposed

## Context
Sign-in is a generic OIDC client in `FlowLedger.Web` (ADR 0008). Authentik is LAN-only, so public users cannot use it.
Goal: on the open web users can register with email/password or sign in with Google, Facebook, X, Microsoft, Apple;
the operator's Authentik login keeps working on the local domain.

## Decision
* **Local accounts**: ASP.NET Core Identity (MIT, in-box) hosted in the Web BFF, backed by a **separate identity
  store** (own schema/database, own connection string, own DB role). It holds credentials and login records only,
  never financial data. Email confirmation, lockout, password-breach check (HIBP k-anonymity), optional TOTP/passkeys.
* **Social/OIDC**: first-party handlers (`AddGoogle`, `AddFacebook`, `AddMicrosoftAccount`) and community
  `AspNet.Security.OAuth.*` (Apple, X). Each provider is enabled only when `Auth:External:<Name>:ClientId/ClientSecret`
  is set. The existing generic `Auth:Oidc:*` (Authentik) stays unchanged.
* **One pipeline**: every login source normalises to `(issuer, subject, email, email_verified)` and flows through the
  existing `POST /api/users/resolve` -> tenant mapping. Local users get issuer `flowledger-local` and a random GUID
  subject (never the email). Auto-linking by email stays opt-in (ADR 0008 addendum) because social email claims vary
  in trustworthiness; use link codes.
* **Abuse controls**: rate limits and lockout on register/login/reset, CAPTCHA hook (Turnstile) behind a flag, and
  `Signup:Mode = Open|Invite|Closed`.
* **Rejected**: running a public Authentik/Keycloak/OpenIddict server (new operational surface; we only need a client);
  storing users in the financial DB (violates ADR 0023).

* **Challenge behaviour changes**: today the default challenge redirects straight to Authentik, which public visitors cannot
  reach. The default becomes a FlowLedger login page; the Authentik button shows only on the local domain
  (`Auth:Oidc:ShowOnHosts`). Identity's cookie is unified with the existing cookie scheme so the `fl_tenant` claim and
  tenant revalidation keep working. X often returns no email: such logins are unverified and never auto-link.

## Consequences
New project `FlowLedger.Identity` (store + endpoints). Web gains register/login/forgot/confirm pages. X login depends on
a community package; it is optional and flag-gated.
