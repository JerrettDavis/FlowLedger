# Legal pages, data export and retention (operator guide)

When you let other people sign up, you are the data controller for what they store. FlowLedger ships the plumbing and a **template**;
the words are yours to write. Nothing here is legal advice, and nothing in the shipped template should be published unchanged.

For *what is stored, where, for how long and who receives it*, the single source of truth is
[data inventory and retention](../privacy/data-inventory-and-retention.md). This page does not restate those facts, so the two cannot drift apart.
Use that page to fill in the placeholders below.

## Privacy Policy and Terms of Service pages

Both pages exist **only when sign-up is available**, meaning either of:

- FlowLedger's own sign-up is on (`Signup:Mode` is `Invite` or `Open`; see [public sign-up](public-signup.md)), or
- OIDC tenant creation is on (`Auth:SignUp:Mode` admits new tenants: `Open`, or `InviteOnly` with an allowlist configured).

On a default (closed) install there are no `/legal/*` routes and no links. When sign-up is available:

| Where | What appears |
|---|---|
| `/legal/privacy`, `/legal/terms` | The pages themselves. Anonymous, so a visitor can read them before signing up. |
| Sign-in and register pages (`/auth/login`, `/auth/register`) | Links to both, plus a "please read" note on the register form. |
| Footer of the signed-in app | Links to both (open in a new tab). |

### Configuration (`Legal:*`, set on the **web** service; env form `Legal__PrivacyUrl`)

| Setting | Meaning |
|---|---|
| `Legal:OperatorName` | Your organisation's legal name. Fills the template's "who is responsible" and terms text. |
| `Legal:ContactEmail` | Where privacy requests go. |
| `Legal:PrivacyUrl`, `Legal:TermsUrl` | Point the links at documents you host elsewhere. Only absolute `http`/`https` URLs are accepted; anything else is ignored and the built-in page is used. |
| `Legal:PrivacyText`, `Legal:TermsText` | Plain text that **replaces** the built-in template (and its warning banner). A blank line starts a new paragraph. It is HTML-encoded: no markup is interpreted. |
| `Legal:LastUpdated` | Free text shown as "Last updated". Unset, no date is claimed. |

### The template is not finished text

Until you set `PrivacyText` / `TermsText` (or a URL), each page shows a "Template - not legal advice" banner and highlighted
`[OPERATOR: ...]` placeholders. You must complete or remove every one and have the result reviewed by a qualified lawyer for the
places you and your users are located. The template deliberately makes **no** statement about retention periods, subprocessors, your
legal basis, users' statutory rights, liability or governing law: those are facts about *your* operation, not the software.

Suggested checklist for the policy text, with where the facts live:

1. The data you collect and its purpose: [data inventory](../privacy/data-inventory-and-retention.md#data-inventory).
2. Third parties you actually enabled (bank linking, email, payments, hosting, backup storage): [subprocessors](../privacy/data-inventory-and-retention.md#subprocessors-and-third-parties).
3. How long data and backups are kept, and what you promise on deletion: [deletion timeline and backup expiry](../privacy/data-inventory-and-retention.md#deletion-timeline). Publish an SLA no shorter than what your backup retention settings enforce.
4. How to reach you and how requests are handled.

## Export my data (self-service)

Every signed-in tenant can download their own data at **Settings, Your data** (`/account/data`), backed by `GET /api/account/export`.

- **Scope:** the caller's own tenant only. The route takes no scope or tenant parameter; the tenant comes from the verified session, so a crafted query string cannot widen it. The household/admin routes under `/api/data/*` are unchanged and remain admin-gated.
- **Contents:** one CSV per tenant table plus a `manifest.json` with checksums. Columns the app encrypts at rest are written as readable text, so treat the file like a bank statement. It is not password protected. Integration secrets stay encrypted in the bundle.
- **Always available:** the route is deliberately outside entitlement gating, so a lapsed or cancelled subscription never blocks it. Do not add `RequireFeatureOf` to it.
- **Audited** as `tenant.self_export` in the `audit_events` log (see [observability](observability.md#audit-log)); the temporary zip is deleted from the server as soon as it has been sent.
- **Not portable back in:** a single-tenant bundle is for portability and review; it cannot be imported with `POST /api/data/import` (that restores a whole-database dump).
- **Sharded installs (#337):** with `TenantProtection:Sharding` on, the export reads the tenant's own shard plus its host-wide rows on primary (login, link codes) and merges them into one bundle; the manifest is recomputed and re-verified. Only the whole-database dump (`/api/data/export?scope=all`) stays refused on sharded installs.
- **Owner decision (#337):** the export may carry decrypted values of app-encrypted columns, and only the authenticated tenant owner can request it (the route is behind the default authenticated-user fallback policy and acts on the session's tenant only). Every export is audit-logged (`tenant.self_export`, with status code, caller and IP).

## Deleting an account

Today a tenant owner can erase their own data from **Linked logins, Delete my data** (`POST /api/account/delete-my-data`), and an operator can
offboard a tenant. Cancelling the Stripe subscription, crypto-shredding and removing the identity-store login as one user-facing action are
not part of this slice; until they are, process account-closure requests with the operator tooling described in
[data inventory and retention](../privacy/data-inventory-and-retention.md) and cancel any subscription in Stripe yourself.
