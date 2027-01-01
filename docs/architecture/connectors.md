# Bank connectors: SimpleFIN Bridge, Quiltt, MX and Simulated

FlowLedger reads bank data through *connectors*. Four exist; the ones you turn on are set by configuration only (ADR 0010).

| Connector | Turn on with | Who can link banks | How a bank is linked | Typical use |
|---|---|---|---|---|
| **SimpleFIN Bridge** | `SimpleFin__Enabled=true` + `Secrets__EncryptionKey` | Each signed-in household member | On the Bridge website; FlowLedger only reads | A self-hoster tracking their own accounts |
| **Quiltt** | `Quiltt__Enabled=true` + keys | Every tenant (one Quiltt profile per tenant) | Quiltt Connector inside FlowLedger ([ADR 0017](../adr/0017-quiltt-embedded-connector.md)) | Public or multi-user installs |
| **MX** | `Mx__Enabled=true` + credentials | The household tenant only | MX connection widget ([MX guide](mx-integration.md)) | Direct MX contract |
| **Simulated** | Nothing (default when no real connector is on) | Everyone | n/a | Demo, development, tests |

More than one real connector can be on at once; each account remembers which connector it came from. The first enabled connector in the order SimpleFIN, MX, Quiltt, Simulated is the "primary" one. Simulated is off whenever a real connector is on, unless you also set `Connectors__Simulated=true` (fake accounts next to real ones, for trying things out).

Turning on a real connector marks the database as PRODUCTION (or Sandbox for `Quiltt__Environment=sandbox`). The data-environment guard refuses to mix real rows with demo rows, so use a fresh database when you switch (the claim script below does this for SimpleFIN).

## SimpleFIN Bridge

For individual users, see [Connect your bank with SimpleFIN](../simplefin-setup.md). The same illustrated checklist is available in **Connect bank**.

For multiple users, set `SimpleFin__Enabled=true` and the same persistent `Secrets__EncryptionKey` (32 random bytes in base64) on the API and worker. Existing integration and Home Assistant keys remain supported as fallbacks. Back up the key separately. Each signed-in member can choose **Connect bank → SimpleFIN Bridge**, paste a single-use setup token or Bridge access URL, choose accounts and a history start date, then select **Connect and sync**. [Household linking](../simplefin-setup.md#joining-a-household) offers the same choices for an existing personal Bridge. Repeating this replaces only that login’s connection. Imported financial data is shared within the household.

The API adopts the configured legacy URL on startup, encrypting it in the household provider row and warning if multiple existing logins share it. Identical credentials sync once. Other tenants never inherit the URL. Verify the migration before removing the environment URL. Without a key, only the original household flow is available. The daily call cap applies across all connections on the instance.

### Legacy single-household configuration

[SimpleFIN Bridge](https://bridge.simplefin.org) is a low-cost personal aggregator. You link institutions on the Bridge site, then FlowLedger pulls accounts and transactions through one read-only access URL.

### Set up

1. Create a Bridge account and link your institutions at <https://bridge.simplefin.org/simplefin/>.
2. Create a SimpleFIN *setup token*. Tokens are single-use.
3. Claim it, which stores the access URL in AppHost user-secrets (never printed or committed), enables SimpleFIN, disables MX and points at a fresh `flowledger_prod` database:

   ```powershell
   ./scripts/simplefin-claim.ps1
   ```

   For Docker or production, put the claimed URL in the environment instead: `SimpleFin__Enabled=true` and `SimpleFin__AccessUrl=https://user:pass@bridge.simplefin.org/simplefin`. The access URL contains credentials, so keep it in secrets or an env file with tight permissions, never in source or logs.
4. Restart the stack, then press **Sync now**. In the setup wizard the SimpleFIN step runs one read-only check against the Bridge.

### Settings

| Key | Default | Meaning |
|---|---|---|
| `SimpleFin__Enabled` | `false` | Turns the connector on |
| `SimpleFin__AccessUrl` | (none) | Claimed access URL (a secret) |
| `SimpleFin__HistoryDays` | `90` | History requested per sync; the Bridge caps a request at 90 days |
| `SimpleFin__BackfillDays` | `0` | One-off deep backfill: pages back in windows of at most 89 days until this many days are covered. Safe to re-run (duplicates are fingerprinted) |
| `SimpleFin__OverlapDays` | `7` | Days re-read before the cursor to catch late-posting items |
| `SimpleFin__DailyCallBudget` | `24` | Hard cap on requests per UTC day; the Bridge allows about 24 |
| `SimpleFin__MonthlyCallBudget` | `0` | Hard cap per UTC month (0 = unlimited) |
| `SimpleFin__CallsPaused` | `false` | Kill switch: no request is sent while true |

Each distinct Bridge normally costs one `GET /accounts` request, shared by the account list and every account's transactions.

### Connect bank and reconnecting

With the legacy flow, **Connect bank** opens the Bridge site in a new tab. Link a new institution or re-authenticate an existing one there, then press **Sync now**. FlowLedger never sees your bank login.

### When an institution needs attention

The Bridge reports per-institution problems ("needs attention", re-authenticate) in the same response that still returns your healthy accounts, so a sync can succeed while one institution has gone stale. FlowLedger treats that as a re-authentication issue:

- The connection shows a **Reconnect** badge. The issue is informational, so it never blocks unattended syncs of the healthy accounts.
- If the Bridge returns no accounts at all, or rejects the access URL (HTTP 401/402/403), the sync fails with a needs-action error instead.
- If Home Assistant sharing is on, a `connection_attention` event ("Reconnect your bank") is sent, at most once a day per connection until it recovers ([ADR 0012](../adr/0012-home-assistant-alerts.md)). It also fires after three failed syncs in a row. It is always on and does not depend on the per-kind selection.
- The issue clears itself on the next clean sync after you re-authenticate at the Bridge.

Some institutions refuse aggregator logins. Credit Karma, for example, often shows "Incorrect Credentials" on the Bridge's reconnect form even with the right password when the account uses two-step verification or social sign-in, because the aggregator behind the Bridge (MX) cannot answer the verification prompt. See [provider outage](../runbooks/provider-outage.md), and ask SimpleFIN support if an institution will not link.

## Quiltt

Quiltt gives every FlowLedger user their own bank linking inside the app. Each tenant maps to one Quiltt profile, and the browser only receives a short-lived session token (the API key stays on the server). Quiltt also sends webhooks (`Quiltt-Signature`, verified with a replay window) that trigger a sync.

| Key | Meaning |
|---|---|
| `Quiltt__Enabled` | Turns the connector on (default `false`) |
| `Quiltt__Environment` | `sandbox` (default) or `production`; production marks the database as real data |
| `Quiltt__ApiKeySecret` | Server-side API key (a secret) |
| `Quiltt__ConnectorId` | Which Quiltt Connector the browser opens |
| `Quiltt__WebhookSecret` | Verifies webhook signatures |
| `Quiltt__InitialHistoryDays` | First-sync history (default `730`) |
| `Quiltt__OverlapDays` | Re-read window for late items (default `14`) |

**Connect bank** opens the Quiltt Connector in the app. The web app's Content Security Policy allows the Quiltt script, API and frame origins only when `Quiltt__Enabled` is on for the web app. Keep that flag in step with the API's: the Web container reads it from `.env`. Sandbox testing: [quiltt-sandbox-scenarios.md](../quiltt-sandbox-scenarios.md).

Quiltt limits sessions per profile, so FlowLedger never auto-creates profiles during sync: tenants with no Quiltt connection are skipped.

## MX

MX is an aggregator you contract directly. Setup, credentials and the webhook flow are in [mx-integration.md](mx-integration.md). With MX, **Connect bank** warns that creating the connection is a billable provider call and then opens MX's connection widget.

## What "Connect bank" does

The button asks the server which connectors you can link with (`GET /api/integrations/link-options`): Quiltt for any user, SimpleFIN for members with encrypted storage enabled, MX for the household tenant only, never the simulated one.

- **One connector:** it starts straight away (Quiltt opens the in-app Connector, SimpleFIN asks for your token when encrypted storage is enabled, MX confirms the billable call and opens its widget).
- **Several connectors:** a chooser lists them, so you can pick SimpleFIN even when Quiltt is also configured.
- **One fails to start** (for example the Quiltt Connector is blocked by the browser or misconfigured): you get a warning naming it and are offered the remaining connectors instead of a dead end. The failure is logged.
- **No usable options, or the endpoint is unreachable:** it falls back to the older single-provider behaviour (Quiltt if enabled, otherwise the Bridge or the provider widget).

If you only use SimpleFIN, set `Quiltt__Enabled=false` so Quiltt is not offered.

## Health, retries and budgets (all connectors)

- Every connector reports problems with one shared vocabulary ([ADR 0018](../adr/0018-connector-error-handling.md)): re-auth required, invalid credentials, institution/provider/service unavailable, rate limited, disconnected.
- The scheduled sync consults one retry policy: back-off windows, "waiting for you" when only you can fix it, and bounded retries.
- Each real connector has daily and monthly call budgets and a `CallsPaused` kill switch; limits are recorded in the provider call ledger.
- Connection health is shown on the Connectors page and as a badge next to each institution.

## Invoice Ninja and other plugins

Invoicing and accounting systems are not bank connectors. They use a separate plugin contract ([ADR 0025](../adr/0025-integration-plugins.md)); see the [Invoice Ninja guide](../invoice-ninja.md).

## Backups and data environment

Real connectors write PRODUCTION data. Keep the data-environment marker, `Quiltt__Environment` and `Mx__Environment` in agreement (see [backups and recovery](../self-hosting/backups-and-recovery.md)).
