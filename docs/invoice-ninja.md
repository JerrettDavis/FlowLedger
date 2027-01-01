# Invoice Ninja

FlowLedger can connect to an [Invoice Ninja](https://invoiceninja.com) account through an API token. This release is the foundation only: you can connect, test and disconnect. Importing or exporting invoices, payments and expenses comes in later phases (see the [ADR](adr/0025-integration-plugins.md)).

## Turn it on

| Setting | Default | Meaning |
|---|---|---|
| `InvoiceNinja__Enabled` | `false` | Off: the card is hidden and every plugin route refuses, the server validation request routes included (404, no probe is sent). |
| `Secrets__EncryptionKey` | none | Required to store the token. Without it the plugin reports itself disabled. The older `Integrations__EncryptionKey` and `HomeAssistant__EncryptionKey` are still honoured as fallbacks. |
| `InvoiceNinja__CallsPaused` | `false` | Kill switch (`InvoiceNinja:CallsPaused`): every outbound Invoice Ninja call is refused while it is `true`, including the validation probe: a new server submission is refused with 503 "paused" and nothing is recorded. |
| `IntegrationHosts__Mode` | `Allowlist` | `Allowlist` or `Open`. `Open` lets any valid server be used without approval. It is for self-hosted installs only and is ignored when `SAAS_MODE` is on. |
| `IntegrationHosts__AutoApprove` | `false` | When `true`, a submitted server whose automated checks all pass is approved without an operator. |

## Create an API token

In Invoice Ninja open Settings, Account Management, Integrations, API tokens, and create a token. Then open FlowLedger, go to Integrations, and use the Invoice Ninja card.

- The server address must be `https://`. Plain http, IP addresses, local or internal names, user names and fragments are refused. In `Allowlist` mode a non-default port (anything but 443) is refused; `Open` mode allows it.
- Exception: on a self-hosted install (not `SAAS_MODE`) the household owner (the household tenant, signed in with the Owner role) may connect a server on the local network directly, without submitting it for validation. That covers loopback and private IP addresses and local names (`localhost`, `*.local`, `*.lan`, `*.internal`, `*.home.arpa`, or a single-label name), over http or https and on any port, for example `http://192.168.1.20` or `https://ninja.lan:8443`. The card shows the token field and Connect for any address in that case, and still offers Submit for validation for a public server. The status route reports this as `localNetworkAllowed`; it only tells the card which form to show, and the server-side gate still decides every save and request, so a hosted tenant gains nothing by faking it.
- Only the server root is supported. A base URL with a sub-path such as `https://host/ninja` is NOT supported: the path is dropped and the server root is used.
- The hosted service is `https://invoicing.co`. It is the plugin's official host and is pre-approved: use the "Use invoicing.co" button, paste the token and connect.
- Each signed-in household member has their own connection: the API keys it by the acting login (the Web app's signed `X-Login-Id`), so another member of the same tenant sees "not connected" and cannot test, replace or disconnect your token. A request that names no login (an API client without the Web app) uses one shared connection for the tenant, under a fixed identity that does not change when the tenant's ledger id is re-keyed.
- The token is write-only. FlowLedger validates it (no spaces or control characters, at most 512 characters), checks it against the server, stores it encrypted, and never shows it again.

## Your own server: validation requests

A server that is not official must be approved before FlowLedger sends it a token, because a user-supplied address is a request-forgery risk.

1. Enter the server address and choose Submit for validation.
2. FlowLedger probes the server automatically: it must be reachable, have a valid TLS certificate, resolve to public addresses only, and look like Invoice Ninja. The probe treats a 401 or 403 answer with the JSON body `{"message":"Invalid token"}` (plus one of Invoice Ninja's version headers) as the Invoice Ninja fingerprint. Submitting again within 10 minutes returns the stored result instead of probing again. That holds for simultaneous submissions too, across API instances: one submission atomically claims the probe (a claim lasts at most 2 minutes). The probe runs on the server's own 60-second budget, so a submitter who disconnects mid-probe does not cancel it: its result is still recorded and the cooldown stands. Recording the result and any automatic approval get their own short server-side budget, so a probe that runs into its deadline is still recorded and an all-passing probe is still approved automatically after the submitter disconnects. A probe that fails after it may have reached the server is recorded as a failed check (the cooldown applies); only a probe that stopped before sending anything gives the claim back at once and every other one gets the stored result, marked `probeInProgress` while the probe is still running.
3. An operator approves or rejects the server (API only for now: the pending queue and decide routes, available to the household owner). With `IntegrationHosts__AutoApprove=true` a server whose checks all pass is approved automatically, unless the operator rejected or revoked it while the checks ran: an operator decision is never overwritten. A rejection shows its reason on your card.
4. Once the server is approved, enter the token and connect.

Each tenant may have at most 5 submissions pending at once and may submit at most 10 times in 24 hours; beyond that a submission is refused with an error on the address field. The pending limit only applies to a server that is still waiting for a decision: a server the operator already approved (or refused) is always answered, so it still counts toward the daily limit but never toward the pending one.

Known limitation: in `IntegrationHosts__Mode=Open` with the directory on, the card does not know the mode. For a server it does not recognise it still shows Submit for validation, and it only shows the token field once the server is approved. The API itself accepts any valid server in Open mode (the setup route connects without an approval), except a server the operator rejected or revoked: that stays refused in every mode.

If you connect while the server is still pending, the token is saved but nothing is sent to the server. The card shows "waiting for approval". After approval, choose Test connection to verify the token and finish connecting.

Approvals are global: once a host is approved, any tenant can use it. Rejecting or revoking a host disconnects every connection to it (data kept) and raises a "needs attention" alert.

### Where approvals exist

The approval list lives in the tenant directory. With `TenantProtection:Directory` off (the default) there is no store, so only official hosts work (the host request routes answer "unavailable"), unless `IntegrationHosts__Mode=Open` on a self-hosted install. The household owner on a self-hosted install may also connect to a local-network server, directly from the card (see above).

The gate is applied when a connection is saved, again after the connection test and before the connection is written (under a per-server lock that an operator decision also holds while it decides and marks connections, so the operator's decision always wins: a server revoked while the test was in flight leaves the connection needing attention with the revocation alert, never connected, and a revocation mark is never cleared by a test that raced it), before every request, and whenever the card shows a connected status. It fails closed. Plugin requests are never retried automatically, so every request passes the gate, and the plugin clients keep no cookies between requests.

## Test and disconnect

- Test connection sends an authenticated ping and shows the company name.
- Disconnect removes the stored token and host from FlowLedger (a token-free marker is stored in its place, so a connect or test still in flight can tell it happened) and keeps any links to Invoice Ninja records. It does not revoke the token in Invoice Ninja: delete the token there (Settings, Account Management, Integrations, API tokens).
- If Test finds the token rejected (HTTP 401 or 403), the connection is marked "needs attention" until a later test passes or you connect again. A rate limit, a server error or a timeout does not change the connection state.
- While the connection needs attention (a rejected token or a revoked server), the card still offers Test connection and Disconnect for the saved token, next to the form to connect again.
- A test never writes a token; it only records the result. If you disconnect (or connect again) while a test or a connect is still waiting for Invoice Ninja, your newer action wins: the slower request saves nothing and says the connection changed, so a disconnected token is never brought back.

## Webhooks

Invoice Ninja does not sign its webhooks, so there is nothing to verify them with. Inbound webhooks are a later phase and will need a different trust model.
