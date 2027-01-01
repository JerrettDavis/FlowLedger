# 0025 - Integration plugins (contract, connection storage, host allowlist)

Status: accepted (foundation implemented with Invoice Ninja; later phases deferred)

## Context
FlowLedger talks to bank data providers through `IFinancialDataProvider` (ADR 0016, 0017, 0020) and to QuickBooks Online through its own connection service. Accounting and invoicing systems such as Invoice Ninja have a different shape: they are read and written document by document rather than account by account, a user points them at a server of their choosing, and one remote record can relate to several local rows.

## Decision

### A plugin contract parallel to the provider interface
`IIntegrationPlugin` (a singleton descriptor) and `IPluginConnection` (a scoped, keyed per-tenant connection with Status, Configure, Test and Disconnect) sit next to `IFinancialDataProvider`, not under it. ADR 0020 is unchanged: the provider interface stays one interface and is not widened with document or invoice concerns. Generic routes under `/api/integrations/plugins` serve every plugin through the registry.

The descriptor is data only (id, display name, auth kind, capability flags, provider prefix, secret purpose, official hosts, whether the host allowlist applies). The connection is registered scoped and keyed by the descriptor id because it holds tenant-scoped services.

### Storage reuses `provider_connections`
A plugin connection is one `provider_connections` row per acting login named by the descriptor prefix (`InvoiceNinja-{loginId}`, the verified `X-Login-Id`, which also owns the sealed state; a request that names no login falls back to one shared row per tenant), with its state sealed in `bridge_secrets` under the descriptor's secret purpose, so key rotation and re-encryption treat it like the other connectors. The normalised host is kept in plaintext so a host revocation can find affected rows. Disconnect drops the secret and keeps the row.

### `external_links` is many-to-many
A new `external_links` table relates a remote record (plugin, scope, remote kind, remote id) to a local record (kind, id), tenant-scoped, with an optional payload hash. The remote side is not unique on its own: one payment can link several invoices and one deposit several payments.

### Host allowlist
Where a user supplies the server address, a host has a status per plugin: official (from the descriptor, no row), approved, pending, rejected or revoked. Approval is global (one decision covers every tenant); tenants submit requests and see only their own. Submitting runs an automated probe (reachable, valid TLS, public addresses only, product fingerprint); an operator (the household owner) decides, or `IntegrationHosts__AutoApprove` does when every check passes. Rejecting or revoking puts existing connections to that host into needs-attention with the data kept.

The gate is enforced when a connection is saved and again on every request (the outbound transport refuses a host the gate does not allow and checks resolved addresses at connect time). It fails closed: without the directory store only official hosts pass, unless self-hosted `IntegrationHosts__Mode=Open`, which is ignored under `SAAS_MODE`. The one other exception is the household owner on a self-hosted install, who may reach a local-network server (its own connection pool; never under `SAAS_MODE`). A host the operator rejected or revoked is refused in every mode, Open included.

## Consequences
- A new plugin is a descriptor plus a connection class; routes, status, host requests and the web card pattern are reused.
- Provider interfaces and ADR 0020 are untouched, at the cost of two abstractions to know about.
- On installs without the tenant directory, a self-hosted Invoice Ninja server needs `Mode=Open` (or the official host).
- Approval is operator work unless auto-approve is on; there is no web UI for the operator queue yet (API only).
- Tokens cannot be revoked remotely; disconnect only forgets them.

## Deferred
Reconcile, expenses and tags, document mirroring, scheduled pull, inbound webhooks (Invoice Ninja has no webhook signature), and migrating QuickBooks onto this contract.
