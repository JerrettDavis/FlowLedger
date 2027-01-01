# Column encryption inventory (ADR 0023 P4)

Status: the "encrypt" rows ship behind `TenantProtection:ColumnEncryption` (default false); the transaction text rows also need `TransactionTextEncryption` and the owned-row text rows `OwnedTextEncryption` (each default false). Every other row is a decision with its reason.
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
| `asset_valuations.note` | encrypt | Group `OwnedText` (`TenantProtection:OwnedTextEncryption`, issue #310). Owned row with no tenant column: the tenant is the asset's, the AAD row id is the valuation's own Guid. Entity-only reads. |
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
| `transactions.description` | encrypt | Group `TransactionText` (`TenantProtection:TransactionTextEncryption`). Searched and sorted in memory after decrypt (`TransactionRepository`); the blind fingerprint no longer embeds it. |
| `transactions.merchant_name` | encrypt | Group `TransactionText`. Filter, `GROUP BY`, sort and coalesce projection moved in memory (`TransactionRepository`, `EfBreakdownStore`, `EfTransactionAggregateStore`). |
| `transactions.notes` | encrypt | Group `TransactionText`. Transaction search runs in memory after decrypt. |
| `transactions.suggested_name` | encrypt | Group `TransactionText`. The merchant sort key (`MerchantName ?? SuggestedName ?? Description`) is built in memory. |
| `transactions.tags` | encrypt | Group `TransactionText`. Tag filter and tag breakdown run in memory after decrypt (`EfBreakdownStore`). |
| `transactions.fingerprint` | blind-index-later | Was not a hash: `account\|date\|amount\|UPPERCASED DESCRIPTION` in clear under a unique index. The groundwork now ships behind `TenantProtection:BlindFingerprint` (default false): new rows store `b1:` + HMAC (`b1p:` when provider anchored), a resumable `--fingerprint-backfill` rewrites the old ones, dedupe matches both forms during the rollout. Stays `blind-index-later` until the flag is on everywhere and the backfill is verified. |
| `transactions.provider_category` | plaintext | Bank taxonomy label, not user text. |
| `transaction_splits.notes` | encrypt | Group `OwnedText` (`TenantProtection:OwnedTextEncryption`, issue #310). Owned row with no tenant column: the tenant is the transaction's, the AAD row id is the transaction id (the split's own id is temporary at insert and renumbered by a shard move). Entity-only reads (the query guard refuses any SQL over it). |
| `merged_transactions.snapshot` | encrypt | Group `TransactionText`. `DuplicateStore.MergeAsync` seals it explicitly (raw-SQL insert; AAD tenant, table, column, duplicate id). The key column is `duplicate_id`. `DataRetention` blanks it to the empty string without reading it; readers treat the empty string as "nothing to open". |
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
| `quickbooks_links.company` | plaintext | Environment and opaque Intuit realm ID used for indexed reconciliation. |
| `quickbooks_links.remote_account` | plaintext | Opaque account ID used in the remote transaction uniqueness index. |
| `quickbooks_links.remote_id` | plaintext | Opaque Intuit record ID used for duplicate detection and concurrency control. |
| `quickbooks_links.entity` | plaintext | QuickBooks record type from a fixed enum. |
| `quickbooks_links.payload_hash` | plaintext | SHA-256 digest of the outgoing request used to verify retry consistency. |
| `external_links.plugin_id` | plaintext | Plugin descriptor id; part of the uniqueness index. |
| `external_links.scope` | plaintext | Opaque remote account or company scope; part of the uniqueness index. |
| `external_links.remote_kind` | plaintext | Remote record type from a fixed per-plugin set. |
| `external_links.remote_id` | plaintext | Opaque remote record ID used for duplicate detection and reconciliation. |
| `external_links.local_kind` | plaintext | FlowLedger row type from a fixed set. |
| `external_links.payload_hash` | plaintext | SHA-256 digest of the outgoing request used to verify retry consistency. |
| `provider_connections.institution` | encrypt-later | Bank name; written by raw SQL (`EfProviderConnectionStore`). |
| `provider_connections.member_provider_id` | blind-index-later | The webhook resolver finds the tenant from this value (unscoped lookup); needs an HMAC column. Plugin rows (`QuickBooks-`, `InvoiceNinja-`) hold a plain tag or the normalised server origin, which host revocation matches by equality across tenants (`EfPluginHostRevocation`); an HMAC column must keep that lookup. |
| `provider_connections.provider_name` | plaintext | Connector id; part of the unique index. |
| `provider_connections.status` | plaintext | Enum text. |
| `provider_connections.bridge_secrets` | sealed-already | `SecretBox` v2 binds the per-login SimpleFIN and QuickBooks credentials to the tenant, purpose and connection row. |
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
| `integration_host_requests.plugin_id` | plaintext | Plugin descriptor id; part of the uniqueness index. |
| `integration_host_requests.host` | plaintext | Normalised origin (`https://host[:port]`, no path or query) the tenant asked to have approved; equality-queried against the global `directory.integration_hosts`, which holds the same value in plaintext. |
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

## Transaction text (issue #296)

`transactions.description`, `merchant_name`, `notes`, `suggested_name`, `tags` and `merged_transactions.snapshot` are the `TransactionText`
group of the catalog. They are encrypted only when `TenantProtection:TransactionTextEncryption=true` (default false), which needs
`ColumnEncryption`, the blind fingerprint **on** (`BlindFingerprint`, not just the read stage) and, before the backfill touches a row, no clear
fingerprint left (`--fingerprint-verify --require-complete` exits 0). The host refuses to start with the flag on and the blind fingerprint off, the
backfill refuses to run while a clear fingerprint remains, and the startup guard reports clear fingerprints with the flag on. With the flag off
nothing in this section changes: the catalog group is inactive, the query guard lets SQL use the columns and the stores keep their SQL queries.

What was done to each site (flag on; flag off keeps the SQL path, and parity tests compare both on the same seeded data):

| Site | Flag on |
| --- | --- |
| `TransactionRepository.ListAsync` / `ListAfterAsync` / `CountMatchingAsync` | A text search keeps every non-text filter, the date and amount orders and the keyset in SQL and streams the ordered rows, matching `description`, `merchant_name` and `notes` in memory and stopping when the page is full. A text sort (merchant or description) keeps only `(id, dates, sort key)` of the matching rows, sorts those and loads just the page. A count streams and counts. |
| `EfBreakdownStore` | The merchant and tag filters, the merchant and tag grouping and the totals, sums, daily series and top list that depend on them run on the streamed, decrypted rows. Category and account groupings with no text filter stay a SQL `GROUP BY`, and their projection no longer names a text column. |
| `EfTransactionAggregateStore` | The merchant shape groups the plain rows and the split parts in memory (merchant name, else description). Category and month shapes stay SQL. |
| `DuplicateStore.MergeAsync` | Seals the snapshot JSON with `IEnvelopeCipher.Encrypt` before the raw `INSERT`. |
| `ColumnExportDecryptor` | Decrypts these columns in the tenant bundle (the key column of `merged_transactions` is `duplicate_id`). A whole-database snapshot stays ciphertext. |

Everything else that touches the text already worked on loaded entities and needs no change: categorization rules and merchant aliases (matched
against `Transaction` objects in `CategorizationService`), recurring and transfer detection, imports, the sync dedupe, the CSV/JSON exports, and the
AI features (they receive decrypted entities and keep the text in memory only).

**Known differences of the in-memory path** (documented, not hidden): the in-memory text order is case-insensitive then ordinal (the same on every host, no ICU or glibc dependency), while the database orders by its own collation
(a C-locale database equals it for text without mixed-case initials; a linguistic `en_US.UTF-8` one also ignores punctuation and accents), so rows that differ only
that way can order differently (date, creation time and id tie-breaks are identical); the case-insensitive
match uses `ToLowerInvariant` and `OrdinalIgnoreCase`, which equals the SQL `lower()`/`ILIKE` for the text a bank sends and may differ for exotic
Unicode case folding.

**Limits and cost.** Every in-memory read is bounded by `TransactionTextOptions.ScanLimit` (the per tenant quota, 500,000 rows), so a real ledger is
never truncated and a runaway request cannot read more than the quota. A text search over a quota sized tenant is a full decrypt of that tenant; see
the measured numbers in the PR and `TransactionTextPerformanceTests`. There is deliberately **no cache** of decrypted text between requests (it would
put plaintext in process memory for longer than a request and need outbox invalidation); a short-lived per-request stream is the design.

**Left plaintext on purpose.** `transactions.provider_category` (bank taxonomy label) and
`transactions.fingerprint` (blind hash already, separate flag). `categories`, `budgets` and the category rule patterns keep the decisions above.

## Owned row text (issue #310)

`transaction_splits.notes` and `asset_valuations.note` are the `OwnedText` group of the catalog. They are encrypted only when `TenantProtection:OwnedTextEncryption=true`
(default false), which needs `ColumnEncryption` and nothing else (no blind fingerprint, independent of `TransactionTextEncryption`). It is a separate group, not part of
`Core` or `TransactionText`, because `ColumnEncryptionAllowLegacyPlaintext=false` is one global switch: a host already running strict reads would otherwise throw on every
existing plaintext note the moment it was upgraded, before any backfill. With the flag off nothing here changes: the group is inactive, no interceptor touches the rows and
the query guard lets SQL use the columns. The write-off switch is `OwnedTextEncryptionWrite=false` (same story as the text group); the CLI group name is `owned`
(`--column-encryption-decrypt-all --group owned`, `--column-encryption-verify --require-decrypted --group owned`).

How an owned row (no `tenant_id` column) is handled:

| Site | Behaviour |
| --- | --- |
| Tenant | The owner's. On save: the tracked owner entry (the row is saved through its owner), else the context's ambient tenant. On read: the context's ambient tenant (the owner's tenant query filter already restricted the rows), else the tenant of the owner that same context materialized. An envelope read on a context with neither (an unscoped context that did not load the owner) fails closed with `InvalidOperationException`, never a guess. |
| AAD row id | A split: the owning transaction id (its own `id` is an identity that is temporary at insert and renumbered by a shard move). A valuation: its own client assigned Guid. |
| Backfill, verify, decrypt-all, reencrypt | Join the owner for the tenant; page and compare-and-swap on the row's own primary key (the AAD key of a split is not unique). Same commands, same resumability and audit events. |
| Shard move | The envelopes move verbatim; the verification checksum orders by (AAD key, ciphertext), never by the renumbered split id. |
| Tenant export | `ColumnExportDecryptor` receives the exported tenant (an owned CSV has no `tenant_id` column) and opens the notes; a whole-database snapshot stays ciphertext. |
| Schema | `WidenOwnedTextColumns` widens both columns to `SealedLength` (metadata only). |

Known limits (decisions recorded in the PR): the AAD of a split binds the transaction, not the individual split, so two splits of one transaction could have their notes swapped by
someone with raw database write access and it would not be detected (a valuation has no such gap); `merged_transactions.snapshot` embeds split notes and is sealed only by
`TransactionTextEncryption`.

## Remaining gaps and what each needs (issue #310)

None of these changed in the owned-row work. Each needs a decision before code, not more plumbing:

| Row | Blocked on |
| --- | --- |
| `assets.name` | Moving the `ORDER BY name` in memory changes the sort collation (database collation versus ordinal) for the assets list; and the column belongs to no existing group, so it needs its own flag for the same strict-read reason as `OwnedText`. Product call: accept the sort difference. |
| `accounts.institution`, `provider_connections.member_provider_id` | A blind index. `member_provider_id` is how the webhook resolves the tenant with an unscoped lookup, so the HMAC key cannot be per tenant; it needs an install-wide key and a migration for the hash column. Security call: install-wide keyed hash scope and key rotation story. |
| `category_rules.pattern`, `merchant_aliases.pattern`, `recurring_dismissals.suggestion_key` | A blind index (uniqueness guard and equality delete over the stored value), per-tenant key is fine here; plus the explicit cipher call in the raw-SQL writers. Needs the hash columns and their backfill. |
| `merchant_aliases.alias`, `suspicious_dismissals.note`, `connector_provider_accounts.name`, `provider_connections.institution`, `integrations.name`, `integrations.config`, `integration_deliveries.target` | Raw-SQL writers: each store needs the explicit cipher call (the `DuplicateStore` pattern) and a proof that no SQL reads the column. `integrations.config` also feeds the delivery path; the credential fields in it are already `SecretBox` sealed. Each is a separate small change behind its own group; none is blocked technically, they were left out so this change stayed reviewable. |
| Provider credentials, raw archive | Stay on `SecretBox` v2 until the key-provider work (P6) lands. |

## Search, rules, duplicate and transfer detection

| Feature | Needs | Decision |
| --- | --- | --- |
| Transaction search and sort by text | description, merchant, notes | In memory per tenant after decrypt with `TenantProtection:TransactionTextEncryption` on (see "Transaction text (issue #296)"); SQL while it is off. |
| Category rules and merchant aliases | merchant text, pattern equality | Rules are loaded whole per tenant and matched in memory against decrypted transactions (works with the text encrypted); the stored rule pattern itself needs a blind index for the uniqueness guard and stays plaintext. |
| Duplicate detection | amount, date, account, description similarity | Runs in memory on loaded entities (`DuplicateDetector`); the only SQL piece is the fingerprint equality, which now matches both the clear and the blind form. `IsProviderAnchored` replaces the `pid:` prefix test so the blind form (`b1p:`) keeps the distinction. |
| Transfer detection | amount, currency, date, account | SQL join on amounts and dates only (`ListTransferCandidatesAsync`); no text, unaffected. |
| Sync dedupe | provider transaction id inside the fingerprint | Blind-indexed fingerprint (shipped, flag off by default; both forms matched during the rollout). |
| Recurring and bill-sheet matching | merchant text | In memory (`RecurringDetector`, `BillSheetService`); `sheet_bills.match_text` is encrypted now because it is only read by those in-memory matchers. |

## Transaction text encryption plan

Tracked in [#296](https://github.com/JerrettDavis/FlowLedger/issues/296). Implemented behind `TenantProtection:TransactionTextEncryption` (default
false); the section above describes the result. What remains is rollout. The owned `transaction_splits.notes` shipped with issue #310 (next section).

**Task list status**

1. Roll out the blind fingerprint to all instances and verify (`--fingerprint-verify --require-complete` exits 0). Operator step, enforced by the
   host check, the backfill refusal and the startup guard.
2. Text read port: the stores are the port (`ITransactionRepository`, `IBreakdownStore`, `ITransactionAggregateStore` are Application abstractions that
   never expose a SQL predicate); each is parity tested flag on versus off. Done.
3. Catalog rows (`EncryptedColumnGroups.TransactionText`): done for the transaction columns and the merge snapshot. `transaction_splits.notes`
   shipped separately as the `OwnedText` group (issue #310, see "Owned row text").
4. Explicit cipher calls in raw-SQL writers: `DuplicateStore` done. Suspicious dismissals, merchant aliases and category rule patterns are separate
   rows of this inventory (not transaction text) and keep their own decisions.
5. Flag, write-off mode (`ColumnEncryptionWrite=false`), decrypt-all (all groups), reencrypt (all groups), startup guard (per group): done.
6. Export decryption: done.
7. Benchmark: `TransactionTextPerformanceTests` (large seeded tenant) and the numbers in the PR. Decision: streaming, no cache.
8. Rollout: fingerprint backfill and verify, `--column-encryption-backfill --dry-run`, one tenant (`--tenant`), all, `--column-encryption-verify
   --require-complete`, then `ColumnEncryptionAllowLegacyPlaintext=false`. Rollback: `ColumnEncryptionWrite=false` on every instance, decrypt-all until 0
   remain, `--column-encryption-verify --require-decrypted` exits 0, then the flag off.
