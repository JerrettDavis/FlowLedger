# Invoice Ninja integration and a pluggable integration system

Status: **draft, awaiting owner approval** (nothing is built). Date: 2026-12-31.

## Intent and why

Users should be able to link their own Invoice Ninja (self-hosted or hosted at invoicing.co) and have FlowLedger import and sync its data. The owner also wants a broader, extensible, pluggable integration system, because more integrations are coming. Invoice Ninja is the first integration built on that system. QuickBooks Online becomes the second, migrated gradually.

## What exists today (review findings)

| Layer | What it is | Reusable for plugins? |
|---|---|---|
| Bank connectors | `IFinancialDataProvider`, registry keyed by connector id, `ConnectorCallGuardHandler` (ledger, budgets, kill switch), shared sync pipeline. ADR 0020 keeps it one interface. | Patterns yes (registry by id, call guard, ADR 0018 error vocabulary). The interface itself no: it is bank-shaped. |
| Generic integration base (ADR 0016) | Per-tenant REST, SOAP and outbound signed webhooks. `IntegrationUrl` SSRF guard, AES-GCM write-only secrets, delivery log. No inbound webhooks, OAuth, scheduled pulls or retries. | The SSRF guard, secret storage and the per-tenant HTTP clients, yes. |
| QuickBooks Online | Bespoke: `IQuickBooksConnection`, `IQuickBooksExchange`, `QuickBooksLink`, a hard-coded endpoint group in `IntegrationEndpoints.cs`, special cases in `TenantRekeyer`, `SecretReencryptor`, `TenantRoleMatrix`, `column-encryption-inventory.md`. | It is the prototype to generalise. Its `Books*` records (accounts, selection, preview rows, apply, result) are already close to a generic exchange contract. |
| Invoice domain | None. FlowLedger has no invoice, client or receivable concept. | n/a |

Conclusion: a second bespoke integration would duplicate QuickBooks and multiply the touch points (rekey, re-encryption, role matrix, RLS, encryption inventory). A shared contract needs to come first.

## Owner direction (2026-12-31)

Invoice Ninja should let users link invoices to transactions, tag transactions and expenses, and record them in Invoice Ninja, "and more". **Wherever it makes sense to bridge, we bridge.** So the integration is bidirectional where the data models line up, not import-only. Bridges, in priority order:

1. **Payment ↔ bank transaction (reconcile).** Link an Invoice Ninja payment, and through it its invoice(s) and client, to the bank transaction that carried the money. Enriches the bank row, creates nothing.
2. **Invoice ↔ transaction link** for deposits that cover one or more invoices (including split and partial payments).
3. **Expense bridging, both ways.** Match an Invoice Ninja expense to a bank transaction. Or record a FlowLedger transaction as an Invoice Ninja expense (with category, vendor, client for billable expenses, and a receipt reference where available).
4. **Tags.** FlowLedger transaction tags (the existing `Tags` field) ↔ Invoice Ninja expense/payment fields (tags where exposed, otherwise client, project, category or a custom field). Mapping is user-configured, not guessed.
5. **Master data:** clients, vendors, expense categories, projects, products, with name-based suggestions for category and counterparty mapping.
6. **Later:** invoice status and receivables views, expected-income forecasting, and triggers from Invoice Ninja webhooks.

## Goals

- A plugin contract and registry so a new integration is one folder plus one DI line, not edits across the API, rekeyer, role matrix and docs.
- Invoice Ninja plugin, per-login connection with API token and base URL, delivering the bridges above.
- Reuse existing security: the SSRF guard (the base URL is user-supplied and may be self-hosted), encrypted write-only credentials, the tenant isolation tests, and the call guard with budgets.
- QuickBooks keeps working throughout and moves onto the contract without a data migration.

## Non-goals and anti-goals

- No creating or editing invoices in Invoice Ninja from FlowLedger in v1. Recording payments and expenses is in scope, invoice authoring is not.
- No silent two-way propagation of edits or deletes. Every write to either system is previewed and user-confirmed (or an explicit opt-in rule), never an automatic mirror.
- **No double counting.** Most users already receive client payments and card expenses through a bank connector, so the default is match and link, and a new transaction is created only for unmatched rows or non-bank-connected accounts.
- No config-driven "no-code" connector builder. That is a different product.
- Anti-goal: an abstraction so generic it needs `object` payloads and loses typed validation, or one that weakens tenant isolation or secret handling to fit.

## Approaches considered

1. **Copy QuickBooks for Invoice Ninja.** Fastest to ship. Entrenches duplication, and every future integration repeats the cross-cutting edits. Rejected.
2. **Extract a plugin contract, build Invoice Ninja on it, migrate QuickBooks later (recommended).** More up-front design. Second and third integrations get cheap, and the extraction is validated by two real consumers.
3. **Generalise the REST/SOAP base into declarative mappings.** Reuses the most code, but cannot express preview/dedup/link semantics, OAuth or per-entity mapping UIs safely. Rejected.

Pick: **2**.

## Design (approach 2)

### Plugin contract (Application layer)

- `IIntegrationPlugin`: `Id` (`invoice-ninja`, `quickbooks`), `DisplayName`, `AuthKind` (`ApiToken`, `OAuth2`), and a `Capabilities` flags enum (`ImportTransactions`, `ExportTransactions`, `MirrorDocuments`, `InboundWebhooks`, `ScheduledPull`). The pattern follows `ProviderCapabilities`.
- `IIntegrationPluginRegistry`: lists and resolves plugins by id, like `IConnectorRegistry`, and reports which are enabled for the tenant and deployment mode.
- This is a **new abstraction parallel to** `IFinancialDataProvider`, not a split of it. ADR 0020 (bank provider interface stays single) is unaffected. The registry and call-guard patterns are borrowed, nothing is shared.
- Narrow capability interfaces, since plugins differ widely (Invoice Ninja has no OAuth, QuickBooks has no token-only mode): `IPluginConnection` (status, configure, disconnect, and a "test" step), optional `IPluginOAuth` (`BeginAsync`, `CompleteAsync(callback)`, matching `IQuickBooksConnection` as read), `IPluginExchange` (accounts, preview, apply, generalised from `Books*`), `IPluginReconcile` (match remote documents to local transactions and link them), `IPluginPull` (incremental cursor sync) and later `IPluginWebhookReceiver`. A plugin implements only what it supports.
- **Cross-cutting code (verified by reading it).** `TenantRekeyer.Data.cs` (twice) and `SecretReencryptor.cs` pick the secret-binding purpose with `provider.StartsWith("QuickBooks-")` over the shared `provider_connections` table. A **data-only descriptor is enough** for these: `ProviderPrefix` (`QuickBooks-`, `InvoiceNinja-`) and `SecretPurpose` (`quickbooks-online`, `invoice-ninja`) replace the hard-coded branch. `TenantRoleMatrix` lists endpoint names, so generic plugin endpoints use one fixed set of operation names for all plugins. No hook methods needed, but the descriptor's purpose must be bound into the AAD exactly as `SecretBox.Aad(tenantId, Purpose, rowId)` does today, with a test proving a rekey round-trip per plugin.

### Generic persistence

- **Credentials: reuse `provider_connections`** with `provider = "InvoiceNinja-{userId:N}"` (the QuickBooks pattern) and an encrypted JSON blob (URL, token, company), so rekey, re-encryption and tenant-isolation coverage come for free once the descriptor lands. No new connection table.
- `external_links`: generalises `QuickBooksLink` (tenant, plugin, remote scope, entity kind, remote id, local entity and id, payload hash). A payment may link to several invoices and a deposit may cover several payments, so the link model must be many-to-many from the start. `QuickBooksLink` stays as is until a later, separately reviewed migration, and QuickBooks gets an adapter, not a data move.
- Per-connection cursor and last-error state live with the connection (ADR 0018 vocabulary).
- Every new table goes into the tenant-isolation, RLS and column-encryption inventories, and the rekey and re-encryption tests.

### API

- `/api/integrations/plugins` lists plugins. `/api/integrations/plugins/{pluginId}/{status|setup|connect|disconnect|accounts|preview|apply}`. `/api/integrations/quickbooks/*` stays as aliases, so the existing web client is untouched.
- The web UI renders a plugin card and a setup wizard from the descriptor (auth kind decides the steps). The QuickBooks panel stays bespoke until it is migrated.

### Invoice Ninja plugin

- **API facts confirmed from the official docs (spec 5.12–5.14):** base `{base}/api/v1`, hosted `https://invoicing.co`, headers `X-API-TOKEN` and `X-Requested-With: XMLHttpRequest`, token created under Settings > Account Management > Integrations > API tokens, HTTPS required, `GET /api/v1/ping` returns the company and user name (401 when the token is bad), default 20 rows per page with `per_page`, list responses `{data, meta}`, 429 plus `X-RateLimit-Limit`/`X-RateLimit-Remaining` headers, `POST /api/v1/refresh?updated_at=<unix>` for whole-dataset incremental sync, payment refund endpoint, and a webhooks CRUD endpoint.
- **Still unverified, to be resolved by a spike before slice 3** (the docs site did not render the parameter tables, so read the OpenAPI file `openapi/api-docs.yaml` on the `v5-stable` branch, in chunks, or test against a real instance): per-entity `updated_at` filters on list endpoints, the `include` values (payment → invoices, expense → category/vendor/client), how deleted and archived rows appear, whether payments expose a refunded amount, the page parameter and meta shape, webhook event IDs, payload and signature verification, tags on expenses and payments (and whether custom fields can carry them), and numeric hosted rate limits. The design must not depend on any of these until confirmed: where one fails, the fallback is `refresh` or list-and-diff.
- Auth: the user pastes a URL and token (no OAuth). A "Test connection" step calls `/ping` and shows the company, which the user confirms (a token is scoped to one Invoice Ninja company). Multiple companies means multiple connections later.
- The base URL goes through `IntegrationUrl`, with the household-only local-network exception. No redirects, with size and time caps, as in ADR 0016. The client sits behind the call guard with budgets. The plain-HTTP warning in Invoice Ninja's own docs matches our https-only rule for non-household tenants.
- Phases:
  1. **Reconcile (read, link).** Pull payments (with their invoices and clients), preview matches against existing bank transactions (amount, date window, client or invoice number against the description), and link on confirmation. Linking adds client, invoice number(s) and status to the transaction (as link data and optionally tags) and creates nothing. Unmatched payments can be created as income in a chosen account, but only on explicit selection, and only by default for accounts that are not bank-connected.
  2. **Expenses, both directions.** Import Invoice Ninja expenses with the same match-first logic, and with a category mapping. Export: pick FlowLedger transactions and record them as Invoice Ninja expenses (category, vendor, client for billable ones, notes, tags where supported), previewed, idempotent through the link record, and never auto-run. A pending export reuses its request ID, as QuickBooks does.
  3. **Tags and master data.** A user-configured mapping from FlowLedger tags to Invoice Ninja fields, plus clients, vendors and categories pulled for suggestions.
  4. **Read-only document mirror** (`external_documents`: kind, number, counterparty name, amount, balance, due date, status) for outstanding receivables, invoice-matching suggestions and expected-income hints in forecasts. Needs its own short design.
  5. **Scheduled incremental pull** (cursor on `updated_at`), then an optional inbound webhook receiver as a pull trigger, then optional auto-link rules for high-confidence matches.
- Sync semantics: idempotent, with the cursor stored on the connection and a configurable overlap window. Currency must match the account, as in QuickBooks, and no FX in v1. Remote edits or deletions after linking raise a "changed in Invoice Ninja" flag for review rather than rewriting the local row.

## Delivery slices (each a PR, flag-off until the last)

1. ADR 0025 (plugin contract) plus the contract, registry, descriptor-driven rekey and re-encryption, generic `external_links` table and generic endpoints/role-matrix names, with tenant, RLS, rekey and inventory tests. No behaviour change.
2. Spike: resolve the unverified API facts above against the OpenAPI file and a real or demo instance, and record recorded-response fixtures.
3. Host allowlist: `integration_hosts` and `integration_host_requests`, seeded official hosts, submit and status endpoints, automatic validation probe, operator review screen, connect-time enforcement and revocation handling, with SSRF and tenant-isolation tests.
4. Invoice Ninja client and connection (setup, test via `/ping`, disconnect), secret tests, API plus a basic wizard that uses the allowlist.
5. Reconcile: payments → bank transaction matching and linking (phase 1), with a plugin card in the UI.
6. Expenses both directions, tags and master-data mapping (phases 2 and 3).
7. Docs and operator guide, the `/setup` readiness hook, and a live opt-in test like QuickBooks'.
8. Document mirror and receivables view, then scheduled pull, webhook receiver and auto-link rules (phases 4 and 5), and the QuickBooks adapter onto the contract.

## Constraints to respect

CRLF and `dotnet format` caveats, required CodeQL and E2E checks, the 2-3 agent cap for workflows, and worktree gotchas (see project memory). Hosted mode (`SAAS_MODE`) is supported through the host allowlist below: a user-supplied URL to an arbitrary host is an SSRF risk, so in hosted mode a tenant can only connect to an approved host.

## Hosted mode: host allowlist and validation requests (owner decision)

Hosted installs allow Invoice Ninja, but only against **approved hosts**. Users can submit a host for validation, and official hosts are pre-approved.

- **Seeded, always approved:** `https://invoicing.co` (and the official `*.invoicing.co` hosted subdomains if they exist, to be confirmed), as plugin-descriptor data (`OfficialHosts`) so each plugin ships its own. The seed cannot be removed by a request or by an operator edit, only by a code change.
- **Allowlist store:** a directory-level (not per-tenant) table `integration_hosts`: plugin id, normalised host (scheme https, host, port, no path), status (`Official`, `Approved`, `Pending`, `Rejected`, `Revoked`), who and when decided, reason, and the last verification result. Approval is per plugin and host, and applies to every tenant. The tenant-scoped side is `integration_host_requests` (tenant, plugin, requested URL, status), so users see only their own requests and no one's data leaks across tenants.
- **Submit flow:** in the setup wizard, entering an unlisted URL shows "This host isn't approved yet. Submit it for validation". Submitting is rate-limited per tenant and per day, deduplicated per host, and refuses non-https, IP literals, `localhost`, `.local`/`.internal` and non-default ports unless an operator allows them. The user sees Pending, Approved or Rejected (with a reason) and can connect once the status is Approved.
- **Validation (automatic, then operator):**
  1. Normalise and apply the existing `IntegrationUrl` rules. DNS must resolve only to public addresses.
  2. A fingerprint probe through the pinned-socket client without any user token: an unauthenticated `GET /api/v1/ping` (or equivalent) must return an Invoice Ninja-shaped 401/JSON response, and the probe must not follow redirects. The exact fingerprint is to be settled in the API spike.
  3. A valid TLS certificate chain for the host.
  4. An operator approves or rejects in an admin screen (extending the `/setup` operator tooling), seeing the automated results and the requester count. Automatic approval is off by default. An operator opt-in could enable it when all checks pass, and is a later option.
- **Enforcement is at connect time, every time, not only at approval.** The allowlist is checked when saving a connection and again on each request through the `IntegrationUrl` guard. The socket-level guard still pins the connection to a checked public address, so DNS rebinding after approval cannot reach private ranges. A revoked host disconnects its tenants' connections into a "needs attention" state (ADR 0018 `disconnected`) without deleting data, and sends an alert to affected tenants.
- **Self-hosted (non-`SAAS_MODE`) installs:** the allowlist is optional. Default is the current rule (household owner may use local addresses, everyone else https public), with an operator setting `IntegrationHosts__Mode=Allowlist|Open` to require the list. The household owner's existing local-network exception stays.
- **Why a request flow at all:** many users run their own Invoice Ninja at `billing.example.com`. The allowlist keeps SSRF and credential-phishing risk (a user pointing the plugin at a malicious host that harvests tokens, or an internal service) off the shared hosted platform, while still letting legitimate self-hosted Invoice Ninja instances in.
- **Abuse limits:** cap pending requests per tenant, store only the URL and status (no tokens or response bodies), and write approvals and revocations to the audit log.
- **Reusable by other plugins:** the table and flow are keyed by plugin id, so a future self-hosted-capable plugin gets the same gate without new work.

## Defaults chosen (owner-overridable)

The `/goal` asked for a plan without stopping to ask, so these are my calls, not approvals:

1. **Primary use is reconciliation and bridging** (payment ↔ transaction, invoice links, expenses, tags), per the owner's direction. The receivables mirror follows.
2. **Hosted mode is supported from v1 through the host allowlist** (owner decision, 2026-12-31). Official hosts are pre-approved, and other hosts need an approved validation request (see the allowlist section). Open signup uses the same rule.
3. **QuickBooks migration is deferred** until after Invoice Ninja ships on the contract.
4. A single Invoice Ninja company per connection in v1.

## Left to the builder

Exact record and type names, the descriptor's shape for cross-cutting registrations, UI component structure, and fixture sourcing.
