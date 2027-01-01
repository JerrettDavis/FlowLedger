# Invoice Ninja

FlowLedger can connect to an [Invoice Ninja](https://invoiceninja.com) account through an API token. This release is the foundation only: you can connect, test and disconnect. Importing or exporting invoices, payments and expenses comes in later phases (see the [ADR](adr/0025-integration-plugins.md)).

## Turn it on

| Setting | Default | Meaning |
|---|---|---|
| `InvoiceNinja__Enabled` | `false` | Off: the card is hidden and every plugin route refuses. |
| `Secrets__EncryptionKey` | none | Required to store the token. Without it the plugin reports itself disabled. The older `Integrations__EncryptionKey` and `HomeAssistant__EncryptionKey` are still honoured as fallbacks. |
| `InvoiceNinja__CallsPaused` | `false` | Kill switch (`InvoiceNinja:CallsPaused`): every outbound Invoice Ninja call is refused while it is `true`. |
| `IntegrationHosts__Mode` | `Allowlist` | `Allowlist` or `Open`. `Open` lets any valid server be used without approval. It is for self-hosted installs only and is ignored when `SAAS_MODE` is on. |
| `IntegrationHosts__AutoApprove` | `false` | When `true`, a submitted server whose automated checks all pass is approved without an operator. |

## Create an API token

In Invoice Ninja open Settings, Account Management, Integrations, API tokens, and create a token. Then open FlowLedger, go to Integrations, and use the Invoice Ninja card.

- The server address must be `https://`. Plain http, IP addresses, local or internal names, user names and fragments are refused. Tenants may only use the standard https port.
- Only the server root is supported. A base URL with a sub-path such as `https://host/ninja` is NOT supported: the path is dropped and the server root is used.
- The hosted service is `https://invoicing.co`. It is the plugin's official host and is pre-approved: use the "Use invoicing.co" button, paste the token and connect.
- The token is write-only. FlowLedger validates it (no spaces or control characters, at most 512 characters), checks it against the server, stores it encrypted, and never shows it again.

## Your own server: validation requests

A server that is not official must be approved before FlowLedger sends it a token, because a user-supplied address is a request-forgery risk.

1. Enter the server address and choose Submit for validation.
2. FlowLedger probes the server automatically: it must be reachable, have a valid TLS certificate, resolve to public addresses only, and look like Invoice Ninja. The probe treats a 401 or 403 answer with the JSON body `{"message":"Invalid token"}` (plus one of Invoice Ninja's version headers) as the Invoice Ninja fingerprint. Submitting again within 10 minutes returns the stored result instead of probing again.
3. An operator approves or rejects the server (API only for now: the pending queue and decide routes, available to the household owner). With `IntegrationHosts__AutoApprove=true` a server whose checks all pass is approved automatically. A rejection shows its reason on your card.
4. Once the server is approved, enter the token and connect.

If you connect while the server is still pending, the token is saved but nothing is sent to the server. The card shows "waiting for approval". After approval, choose Test connection to verify the token and finish connecting.

Approvals are global: once a host is approved, any tenant can use it. Rejecting or revoking a host disconnects every connection to it (data kept) and raises a "needs attention" alert.

### Where approvals exist

The approval list lives in the tenant directory. With `TenantProtection:Directory` off (the default) there is no store, so only official hosts work (the host request routes answer "unavailable"), unless `IntegrationHosts__Mode=Open` on a self-hosted install. The household owner on a self-hosted install may also connect to a local-network server.

The gate is applied when a connection is saved and again before every request, and it fails closed.

## Test and disconnect

- Test connection sends an authenticated ping and shows the company name.
- Disconnect removes the stored token and host from FlowLedger and keeps any links to Invoice Ninja records. It does not revoke the token in Invoice Ninja: delete the token there (Settings, Account Management, API tokens).

## Webhooks

Invoice Ninja does not sign its webhooks, so there is nothing to verify them with. Inbound webhooks are a later phase and will need a different trust model.
