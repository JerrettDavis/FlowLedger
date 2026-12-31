# Connect QuickBooks Online to a self-hosted FlowLedger

Open **Integrations → QuickBooks Online → Set up QuickBooks**. Each login can use its own Intuit app. No FlowLedger-wide Intuit subscription, shared app or connected test company is required to install FlowLedger. You need an Intuit developer account and permission to authorize the company you want to connect.

## Before you start

- Use the address where you normally sign in to FlowLedger. For production, use HTTPS. For sandbox testing, HTTP is supported only on loopback. If you use a reverse proxy, open the public web address before copying the callback.
- The API needs a persistent encryption key. Keep your existing key. For a **new** installation without one, generate 32 random bytes with `openssl rand -base64 32`, store the output securely as `Secrets__EncryptionKey`, and restart the API. Keep a protected backup. Replacing the key without rotation can make existing credentials unreadable.
- On upgrade apply the QuickBooksLinks migration using your usual deployment process. If row-level security is enabled, reapply the generated tenant policies.
- Leave the Intuit client settings empty to use the wizard. The wizard is available by default on self-hosted installations. Set `QuickBooks__Enabled=false` to disable QuickBooks. Hosted mode (`SAAS_MODE=true`) does not allow personal app setup.

## Walk through setup

1. **Create an Intuit app.** Open the [Intuit Developer dashboard](https://developer.intuit.com/app/developer/dashboard) from the wizard. Create an app for QuickBooks Online and select the Accounting scope (`com.intuit.quickbooks.accounting`). Start with **Sandbox** to use a test company. For a real company, meet Intuit’s production requirements and choose **Production**.
2. **Register the redirect URI.** Copy the exact address shown in FlowLedger, for example `https://ledger.example.org/quickbooks/callback`. In the Intuit app, add it to the redirect URIs for the selected environment and save it. Include the port if shown. Confirm in FlowLedger and continue.
3. **Save your app keys.** Open the app’s Keys and credentials page. Use development keys for sandbox or production keys for production. Paste the client ID and client secret into FlowLedger and choose **Save keys**. The API encrypts the credentials for your login. It never returns the secret to the wizard. Choose **Finish later** to return to Integrations without authorizing a company yet.
4. **Authorize a company.** Choose **Authorize in Intuit**, select the company and approve accounting access. Return to FlowLedger under the same login within ten minutes. Verify the displayed company ID and environment before proceeding. Authorization alone creates no transactions.

## First exchange

Start with a short date range and one known posted transaction. Select **Import or export**, choose the direction and pair a checking or savings account with a QuickBooks bank account, or a credit card with a credit card. Match currencies. Choose **Preview transactions**, check the sign and amount, and include only the intended row. The final button writes to the named destination. Run preview again to confirm the linked item is no longer offered.
## Review and exchange transactions

Select Import or export. Choose a FlowLedger account and a QuickBooks bank or credit card account of the same currency. Choose dates up to one year apart. For exports choose the expense account for outflows and card refunds, and the income account for bank deposits. These defaults apply to the selected batch. Expand Category overrides to map individual categories, including split lines. Review the mapping before exporting. Split notes are sent to QuickBooks as line descriptions.

Preview reads both ledgers. Select unflagged excludes same-day, same-amount candidates. For an existing transaction, clear the selection and use Link existing on the import preview. This saves the association without creating or editing transactions. Only include a flagged row as a new entry if it represents a separate transaction. Apply up to 500 rows at once. A new preview excludes linked items. Exports post individually. If interrupted, preview again with the same mapping and check the company ledger before retrying. A pending export reuses its original request ID. If an unconfirmed export appears in QuickBooks, use the import preview and select Link existing beside the matching item. Check the dates, descriptions and amounts first. Confirming a transfer links both sides.

Imports record posted activity. They do not overwrite balances or propagate later edits or deletions. Balanced positive purchase and deposit lines import as splits. Map each QuickBooks line account to a single FlowLedger category. Unmapped lines retain their amounts without a category. Review complex splits flagged for import as one total.

Import each side of a QuickBooks transfer or card payment into its corresponding local account. FlowLedger pairs the legs by their QuickBooks ID. To export a linked transfer, select the outgoing account and map the receiving account under Transfer destinations. Both legs must be posted, have matching amounts, and share a currency. One QuickBooks transfer covers both legs. Missing currency references default to the QuickBooks home currency. Exports require home-currency accounts. Foreign-currency conversion is unavailable.

## Verify before production

Use a disposable sandbox bank account. Import one known deposit, compare the date, amount and sign, then preview again and confirm it is absent. Export one local expense, inspect its bank and expense accounts in QuickBooks, then preview both directions and verify the expense is excluded. Disconnect and verify Intuit access is revoked.

## Changing or removing a connection

Choose **Disconnect** to revoke the refresh token and remove your saved personal app keys. Previously linked transactions remain linked. To move from sandbox to a real company, run setup again, select Production, register the HTTPS callback in production settings and use production keys. Before authorization, **Replace app keys** and **Remove saved keys** let you correct or discard the saved app.

## Troubleshooting

- **Redirect mismatch** — Compare the scheme, hostname, port, path and environment against the address in step 2. Omit any trailing slash. Reopen setup at the correct origin if necessary.
- **Authorization expired or denied** — Choose Connect QuickBooks again. Confirm that the app keys and company belong to the same environment.
- **Missing transactions** — Check the date range and selected accounts. Pending items and already linked transactions are excluded.
- **Rate limit or timeout** — Wait before trying again. Check the company ledger for partially completed exports first.

## Optional server-managed app

An operator can supply `QuickBooks__ClientId`, `QuickBooks__ClientSecret`, `QuickBooks__RedirectUri` and `QuickBooks__Environment` (Sandbox or Production) in the API environment instead. Store the secret in a deployment secret store. Restart the API after changes. Each login still authorizes its own company through **Connect QuickBooks**. Disconnect existing server-managed connections before replacing the app.

### Optional automated sandbox checks

These tests always target the Intuit sandbox. Supply a short-lived accounting access token and company ID as process environment variables named QBO_SANDBOX_ACCESS_TOKEN and QBO_SANDBOX_REALM. Keep tokens out of source control, command history and test output. Leave QBO_SANDBOX_WRITE unset for read-only checks.

    dotnet test tests/FlowLedger.Infrastructure.Tests --filter FullyQualifiedName~QuickBooksLiveSandboxTests

The read test checks the company currency, chart and all supported transaction queries for a 30-day lookback ending on QBO_SANDBOX_DATE (yyyy-MM-dd, default 2026-01-31). The write check uses the same date. Choose a date in an open period. It needs a sandbox company with at least one bank or card account.

The write test creates and leaves one marked 0.01 expense per run, then reads it back and verifies its ID, amount, date and description. Only enable it in a disposable sandbox with a home-currency bank account. Set QBO_SANDBOX_BANK and QBO_SANDBOX_EXPENSE to the corresponding QuickBooks account IDs and QBO_SANDBOX_WRITE to create-test-expense for that run only. Clear the variables after testing. The tests report missing opt-in credentials as skipped. They do not verify browser authorization, so also complete the sign-in and disconnect checks above.

