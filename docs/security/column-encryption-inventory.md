# Column encryption inventory (ADR 0023 P4)

Status: the "encrypt" rows ship behind `TenantProtection:ColumnEncryption` (default false). Every other row is a decision with its reason.
Issue #281. Builds on the [ADR](../adr/0023-tenant-data-protection.md) and the [P4 addendum](../adr/0023-p4-column-encryption-addendum.md).

This file is machine checked (`ColumnEncryptionModelTests`): every string column of a tenant-owned table in the EF model must have a row
below, every row must name a real column, and the rows marked `encrypt` must be exactly `EncryptedColumnCatalog`. Add a column to the
model and the build fails until it is classified here.

## How it was produced

Each candidate column was traced through every reader and writer: EF LINQ in `Infrastructure/Persistence/Repositories`, `Reports`, `Sync`,
`HostStores`, raw SQL (`ExecuteSql*`, Npgsql commands, snapshot export/import), the Application handlers that consume the loaded
entities, and the Api projections. The decisive question is what SQL does with the column:

* **Never touched by SQL** (only loaded as part of the entity, then used in memory): can be encrypted. This is the `encrypt` set.
* **Filtered, sorted, grouped, aggregated, joined or projected in SQL** (`Where`, `OrderBy`, `GroupBy`, `ILike`, `Select`): encrypting would
  silently compare or return envelopes. These stay plaintext until the query is moved in memory or switched to a blind index.
* **Written by raw SQL** (`INSERT ... ON CONFLICT`): the write bypasses EF, so it would store plaintext. Needs an explicit cipher call in the store first.

A runtime query guard (`EncryptedColumnQueryGuard`) enforces the first rule while the flag is on: any query that mentions an encrypted
column other than as a null check throws before translation, so a future change cannot quietly reintroduce ciphertext comparisons.

## Decisions

`encrypt` = envelope in the column (AAD = tenant, table, column, row id). `encrypt-later` = should be encrypted, blocked by the stated reason,
in-memory (decrypt then filter per tenant) is the planned route. `blind-index-later` = needs an exact-match lookup, so a keyed HMAC column
(`IBlindIndexer`) must ship with it. `plaintext` = stays plaintext, with the reason. `sealed-already` = already ciphertext under the older
`SecretBox` (v1/v2) format; it is not re-wrapped here.

| Column | Decision | Reason |
| --- | --- | --- |
| `accounts.name` | encrypt | Entity-only reads; no SQL touches it. Account names often carry the last digits of a number. |
| `accounts.external_account_ref` | encrypt | Provider account reference. No setter is exposed today (always null); protected before it is ever set. |
| `accounts.institution` | blind-index-later | Equality-queried by sync (`a.Institution == pa.ProviderId`; it holds the provider account id). Needs an HMAC column. |
| `assets.serial_number` | encrypt | Entity-only reads. |
| `assets.notes` | encrypt | Entity-only reads. Free text, up to 4000 characters. |
| `assets.name` | encrypt-later | `AssetRepository.ListAsync` orders by name in SQL; move the sort in memory first. |
| `assets.manufacturer` | plaintext | Product catalogue data (make/model), not identifying on its own; low value. |
| `assets.model` | plaintext | Same as manufacturer. |
| `asset_valuations.note` | encrypt-later | Owned collection row: no tenant column, so the AAD tenant must come from the owner. Needs owner plumbing in the interceptors. |
| `asset_valuations.source` | plaintext | Short code (`manual`, `feed`), not user text. |
| `recurring_flows.counterparty` | encrypt | Payee name. Entity-only reads. |
| `recurring_flows.name` | plaintext | Projected in SQL (`PlannedOccurrenceRepository` selects `x.Name`); user label. Encrypt-later after that projection loads the flow. |
| `sheet_bills.payer` | encrypt | Person name. Entity-only reads (`EfBillSheetStore.ToData`). |
| `sheet_bills.service` | encrypt | Entity-only reads. |
| `sheet_bills.account_ref` | encrypt | Account number text. Entity-only reads. |
| `sheet_bills.match_text` | encrypt | Merchant match text, used in memory by the bill sheet. |
| `sheet_bills.name` | plaintext | Bill label shown in the sheet; low sensitivity, ordering done by `sort_order`. |
| `sheet_bills.section` | plaintext | Fixed section name (`Bills`, `Detected`), filtered in SQL. |
| `sheet_bills.frequency` | plaintext | Enum text. |
| `sheet_payments.source` | plaintext | Enum text (`Manual`, `Auto`). |
| `transactions.description` | blind-index-later | Sorted and searched in SQL, and the unique `fingerprint` embeds it (see below). Blocked until the fingerprint is a keyed hash. |
| `transactions.merchant_name` | blind-index-later | `ILike` filter and `GROUP BY` in `EfBreakdownStore`, coalesce projection in `EfTransactionAggregateStore`, sort in `TransactionRepository`. |
| `transactions.notes` | encrypt-later | Only the transaction search (`TransactionRepository.FilteredAsync`, together with description and merchant) reads it in SQL. Move search in memory with description and merchant. |
| `transactions.suggested_name` | encrypt-later | Only the merchant sort coalesce (`MerchantName ?? SuggestedName ?? Description`) reads it in SQL. |
| `transactions.tags` | encrypt-later | `ILike` filter and `GROUP BY` in `EfBreakdownStore` (tag breakdown). |
| `transactions.fingerprint` | blind-index-later | Was not a hash: `account\|date\|amount\|UPPERCASED DESCRIPTION` in clear under a unique index. The groundwork now ships behind `TenantProtection:BlindFingerprint` (default false): new rows store `b1:` + HMAC (`b1p:` when provider anchored), a resumable `--fingerprint-backfill` rewrites the old ones, dedupe matches both forms during the rollout. Stays `blind-index-later` until the flag is on everywhere and the backfill is verified. |
| `transactions.provider_category` | plaintext | Bank taxonomy label, not user text. |
| `transaction_splits.notes` | encrypt-later | Owned collection row (no tenant column), same plumbing as `asset_valuations.note`. |
| `merged_transactions.snapshot` | encrypt-later | JSON copy of the dropped transaction (description, merchant, notes). Written by raw SQL (`DuplicateStore`), so it needs an explicit cipher call; do it with the transaction text. |
| `merged_transactions.fingerprint` | plaintext | Same value as `transactions.fingerprint`, so it carries the clear description until rewritten: the same fingerprint backfill converts it (same key label, so a tombstone equals the row it was cut from). Equality-queried for re-import tombstones. |
| `merged_transactions.reason` | plaintext | Short system reason. |
| `duplicate_dismissals.pair_key` | plaintext | Two row ids, no text. |
| `suspicious_dismissals.note` | encrypt-later | Free text, but written by raw SQL (`EfSuspiciousDismissalStore`); add the explicit cipher call, then encrypt. |
| `recurring_dismissals.suggestion_key` | blind-index-later | Embeds the merchant key; `INSERT ... ON CONFLICT DO NOTHING` needs uniqueness on the stored value, so it needs a keyed hash. |
| `category_rules.pattern` | blind-index-later | Merchant text; raw-SQL insert with a count guard and equality delete. |
| `category_rules.category_path` | plaintext | Category taxonomy path (stays plaintext per the ADR: category ids and paths feed SQL updates and joins). |
| `merchant_aliases.pattern` | blind-index-later | Merchant text; raw-SQL insert, equality delete. |
| `merchant_aliases.alias` | encrypt-later | Merchant display text; raw-SQL insert. |
| `categories.display_name` | plaintext | Taxonomy label, renamed by raw SQL. |
| `budgets.category` | plaintext | Category path; unique key `(tenant, category)` and SQL merge on category moves. |
| `budgets.carried_for_month` | plaintext | A month key. |
| `savings_goals.name` | plaintext | Goal label; low sensitivity, no identifiers. |
| `saved_reports.name` | plaintext | Report label, listed and sorted in SQL. |
| `saved_reports.description` | plaintext | Report label text, no transaction data. |
| `saved_reports.kind` | plaintext | Enum text. |
| `saved_reports.panels_json` | plaintext | Query definitions (panel config), no ledger text. |
| `tax_profiles.filing_status` | plaintext | Enum text. |
| `account_balance_snapshots.currency` | plaintext | ISO code. |
| `account_balance_snapshots.provider_account_id` | plaintext | Opaque provider key; part of lookups and unique indexes. |
| `account_balance_snapshots.provider_name` | plaintext | Connector id. |
| `account_connector_links.provider_account_id` | plaintext | Opaque provider key; raw-SQL upsert, equality joins. |
| `connector_provider_accounts.name` | encrypt-later | Provider account name; written by raw SQL (`EfProviderAccountCatalog`). |
| `connector_provider_accounts.account_type` | plaintext | Enum text. |
| `connector_provider_accounts.currency` | plaintext | ISO code. |
| `connector_provider_accounts.provider_account_id` | plaintext | Opaque provider key (primary key part). |
| `provider_connections.institution` | encrypt-later | Bank name; written by raw SQL (`EfProviderConnectionStore`). |
| `provider_connections.member_provider_id` | blind-index-later | The webhook resolver finds the tenant from this value (unscoped lookup); needs an HMAC column. |
| `provider_connections.provider_name` | plaintext | Connector id; part of the unique index. |
| `provider_connections.status` | plaintext | Enum text. |
| `provider_connections.issue_kind` | plaintext | Enum text. |
| `provider_connections.issue_message` | plaintext | Provider error text, short, shown in health views; no ledger data. |
| `provider_connections.issue_provider_code` | plaintext | Provider error code. |
| `provider_connections.issue_repair_ref` | plaintext | Provider repair handle, not a credential. |
| `sync_cursors.cursor_value` | plaintext | Opaque pagination position, compared in SQL. |
| `sync_cursors.provider_account_id` | plaintext | Opaque provider key. |
| `sync_cursors.provider_name` | plaintext | Connector id. |
| `integrations.secrets` | sealed-already | `SecretBox` v2 (AAD tenant + purpose + row, install key ring). Re-wrapping under the tenant DEK belongs with KEK rotation (P6). |
| `integrations.config` | encrypt-later | JSON including endpoint URLs; written by raw SQL (`EfIntegrationStore`). |
| `integrations.name` | encrypt-later | User label; raw SQL writer. |
| `integrations.kind` | plaintext | Enum text. |
| `integrations.last_error` | plaintext | Transport error text, no payload. |
| `integration_deliveries.target` | encrypt-later | Delivery URL; raw-SQL insert. |
| `integration_deliveries.method` | plaintext | HTTP verb. |
| `integration_deliveries.trigger` | plaintext | Event name. |
| `integration_deliveries.error` | plaintext | Transport error text, no payload. |
| `home_assistant_settings.webhook` | sealed-already | `SecretBox` v2, same as integration secrets. |
| `home_assistant_settings.kinds` | plaintext | Enum list. |
| `home_assistant_settings.last_error` | plaintext | Transport error text. |
| `home_assistant_sent.dedupe_key` | plaintext | Opaque dedupe key, queried and deleted by equality. |
| `outbox_messages.event_type` | plaintext | Event name. |
| `outbox_messages.payload` | plaintext | Serialized domain events (`TransactionsImported`, `SyncCompleted`): ids and counts only, no text. Re-check when an event carries user text. |
| `outbox_messages.completed_handlers` | plaintext | Handler names. |
| `outbox_messages.last_error` | plaintext | Handler error text. |

## Not in the table above

* **Credentials.** Provider connection credentials never reach the ledger database: the SimpleFIN access URL and MX keys are host
  configuration (`SimpleFin:AccessUrl`, `Mx:*`), the integration and Home Assistant secrets are already `SecretBox` ciphertext, and the
  raw-payload archive is object storage written as `SecretBox` v2 (`ObjectStorageRawPayloadArchive`). The archive is not a database column;
  moving it to the tenant DEK is part of rotation (P6).
* **Host-wide tables** (`audit_events`, `job_runs`, `provider_api_calls`, `backup_runs`, `webhook_replays`, `system_settings`, `app_users`,
  `tenants`): no tenant column, handled by the identity/directory split (P2), not by column encryption.
* **Amounts, dates, category ids, directions, statuses, currencies**: plaintext by the ADR (they feed SQL sums, budgets, forecasts and tax).

## Why the transaction text is not in this release

`transactions.description`, `merchant_name`, `notes`, `suggested_name`, `tags` and the `fingerprint` that embeds the description are the
headline columns, and they are deliberately left plaintext here. Encrypting them now would either break features or encrypt nothing:

1. **The fingerprint leaks the description.** `TransactionFingerprint` is the raw string `account|date|amount|DESCRIPTION`, stored in
   `transactions.fingerprint` and `merged_transactions.fingerprint`, with a unique index and equality dedupe. Encrypting the description
   while this stays is cosmetic. **Groundwork delivered** (the follow-up to #294, see the
   [addendum](../adr/0023-p4-column-encryption-addendum.md#blind-transaction-fingerprint-follow-up)): the fingerprint can now be an HMAC blind
   index behind `TenantProtection:BlindFingerprint`, with backfill, verify and dual-form dedupe. It must be on and verified before any
   transaction text column is encrypted.
2. **Four SQL query sites read the text** and must move in memory (decrypt per tenant, then filter, sort, group):
   * `TransactionRepository`: `ListAsync` sort by merchant/description, `FilteredAsync` search (`ToLower().Contains` over description, merchant, notes).
   * `EfBreakdownStore`: merchant `ILike` filter, `GROUP BY MerchantName`, tag `ILike` and `GROUP BY` tags.
   * `EfTransactionAggregateStore`: the merchant coalesce projection feeding `GroupBy(r => r.Merchant)`.
   * `DuplicateStore` / `merged_transactions.snapshot`: raw-SQL write of the dropped row's text.
3. **Exports.** A tenant export bundle is a raw CSV copy of the tables (`DatabaseSnapshotService`), so encrypted columns appear as
   ciphertext in it. Portability needs decrypt-on-export before transaction text (or any column users expect to read in an export) moves.

The machinery in this change (ambient context via interceptors, legacy-tolerant reads, query guard, backfill, verify) is column-generic:
the follow-up adds catalog rows, rewrites the sites above, and re-keys the fingerprint.

## Search, rules, duplicate and transfer detection

| Feature | Needs | Decision |
| --- | --- | --- |
| Transaction search and sort by text | description, merchant, notes | In memory per tenant after decrypt (follow-up). Plaintext today. |
| Category rules and merchant aliases | merchant text, pattern equality | Rules are loaded whole per tenant and matched in memory; the stored pattern needs a blind index for the uniqueness guard. Plaintext today. |
| Duplicate detection | amount, date, account, description similarity | Runs in memory on loaded entities (`DuplicateDetector`); the only SQL piece is the fingerprint equality, which now matches both the clear and the blind form. `IsProviderAnchored` replaces the `pid:` prefix test so the blind form (`b1p:`) keeps the distinction. |
| Transfer detection | amount, currency, date, account | SQL join on amounts and dates only (`ListTransferCandidatesAsync`); no text, unaffected. |
| Sync dedupe | provider transaction id inside the fingerprint | Blind-indexed fingerprint (shipped, flag off by default; both forms matched during the rollout). |
| Recurring and bill-sheet matching | merchant text | In memory (`RecurringDetector`, `BillSheetService`); `sheet_bills.match_text` is encrypted now because it is only read by those in-memory matchers. |

## Transaction text encryption plan

Tracked in [#296](https://github.com/JerrettDavis/FlowLedger/issues/296). Nothing here is implemented yet; the order matters.

**Columns:** `transactions.description`, `merchant_name`, `notes`, `suggested_name`, `tags`, `transaction_splits.notes` (owned row, tenant from the
owner), `merged_transactions.snapshot` (raw-SQL write, also holds the dropped row's clear fingerprint until the fingerprint backfill ran).

**Prerequisite (done, flag off):** the blind fingerprint, rolled out in the order of the addendum (read both, write blind, backfill, verify).

**Redesign, one site at a time, each behind result parity tests:**

| Site | Today (SQL) | Target |
| --- | --- | --- |
| `TransactionRepository.ListAsync` / `FilteredAsync` | `ORDER BY` merchant/description, `ToLower().Contains` over description, merchant, notes | Date/id keyset paging stays SQL on plaintext columns. Text search and text sort load the tenant's rows once (bounded by `TransactionQuota.ProcessingCap`), decrypt, filter, sort and page in memory. |
| `EfBreakdownStore` | merchant `ILike`, `GROUP BY` merchant, tag `ILike` and `GROUP BY` | Load only (date, amount, direction, category, merchant, tags) for the window, decrypt, group in memory. |
| `EfTransactionAggregateStore` | merchant coalesce projection feeding `GroupBy` | Same projection after decrypt; totals by category/date stay SQL. |
| `DuplicateStore.MergeAsync` | raw `INSERT ... snapshot` | Explicit `IEnvelopeCipher.Encrypt` of the snapshot with the row context; `DataRetention` blanks it without reading it. |

**Open design decisions** (measure first): streaming projection versus a per-tenant cache invalidated by the outbox events (`TenantResultCache`
exists); a p95 latency budget for list and search on a quota sized tenant; whether exact word search gets a blind token column or stays a scan.

**Task list**

1. Roll out the blind fingerprint to all instances and verify (`--fingerprint-verify --require-complete` exits 0).
2. Introduce a text read port in Application and move the four sites behind it, with parity tests (flag off and on give the same results).
3. Add the catalog rows (the model gate, query guard, backfill, verify and decrypt-all are column generic and pick them up); owner plumbing for the owned split rows.
4. Explicit cipher calls in the raw-SQL writers (`DuplicateStore`, suspicious dismissals, merchant aliases, category rule patterns).
5. New flag `TenantProtection:TransactionTextEncryption` (default false) with the P4 rollback story (write-off mode, decrypt-all, startup guard).
6. Export: decrypt the transaction CSV columns for the tenant bundle (`ColumnExportDecryptor`).
7. Benchmark and decide cache versus streaming; set the latency budget.
8. Rollout: dry run, one tenant, all, verify, strict reads. Rollback: decrypt-all, then flag off.
