# Invoice Ninja API notes (spike for the plugin foundation)

Research date: 2026-12-31. Sources are the `v5-stable` branch of `github.com/invoiceninja/invoiceninja`
(raw base `https://raw.githubusercontent.com/invoiceninja/invoiceninja/v5-stable/`), referred to below as `src:`.
"OA" means `openapi/api-docs.yaml` (line numbers from the copy fetched 2026-12-31; they drift). Live checks were
two unauthenticated `GET /api/v1/ping` calls (hosted `invoicing.co` and `demo.invoiceninja.com`), no credentials.

Status legend: **confirmed** = read in source or observed live; **partly** = source-derived but not exercised
against a running server; **unconfirmed** = could not be settled from public material.

## Headline correction: unauthenticated ping is 403, not 401

The OpenAPI file and the docs say `401`, but the code returns **HTTP 403** with `{"message":"Invalid token"}`.
`src:app/Http/Middleware/TokenAuth.php` lines 39/48: `return response()->json(['message' => 'Invalid token'], 403);`
(missing, empty, over-191-char or unknown `X-API-TOKEN`). Observed live from `https://invoicing.co/api/v1/ping`
(no token, `X-Requested-With: XMLHttpRequest`):

```
HTTP/1.1 403 Forbidden
Content-Type: application/json
X-APP-VERSION: 5.14.1
X-MINIMUM-CLIENT-VERSION: 5.0.203
Access-Control-Expose-Headers: X-APP-VERSION,X-MINIMUM-CLIENT-VERSION,Content-Disposition,Retry-After
{"message":"Invalid token"}
```

`demo.invoiceninja.com` also returned `403 Forbidden`, `Content-Type: application/json`, `Server: cloudflare`
(its body was not separately captured; same code path). `/ping` sits in the `token_auth` route group (`routes/api.php` L162).
Other 403 bodies from the same middleware: `{"message":"User inactive","errors":{}}`,
`{"message":"Feature not available with free / unpaid account.","errors":{}}` (hosted, unpaid),
`{"message":"User access locked","errors":{}}`. So a client must treat both 401 and 403 as "auth failed".

**Recommended host-validation fingerprint** (unauthenticated probe, no secret sent): `GET {base}/api/v1/ping` with
`X-Requested-With: XMLHttpRequest` and an empty/absent token returns status 403 (accept 401 too), JSON body with
`message == "Invalid token"`, and response headers `X-APP-VERSION` and/or `X-MINIMUM-CLIENT-VERSION` present.
Authenticated confirmation: 200 with `company_name` and `user_name`.

## Items

| # | Item | Status | Answer | Source |
|---|------|--------|--------|--------|
| 1 | `/ping` 200 shape | confirmed | `{"company_name": string, "user_name": string}`; headers include `X-MINIMUM-CLIENT-VERSION`, `X-RateLimit-Limit/Remaining` | `src:app/Http/Controllers/PingController.php` `index()`; OA `/api/v1/ping` (~line 6437) |
| 2 | `/ping` unauthenticated body | confirmed (live + source) | 403 `{"message":"Invalid token"}` (see above); docs claim 401 and are wrong. `AuthenticationError` schema in OA only has `message` | `TokenAuth.php` L39/L48; live 2026-12-31; OA `components/schemas/AuthenticationError` |
| 3 | Auth headers | confirmed | `X-API-TOKEN` required; `X-Requested-With: XMLHttpRequest` is declared on every operation | OA `components/parameters/X-Requested-With`; `TokenAuth.php` L35 |
| 4 | Payments `updated_at` / `created_at` filter | confirmed | Query params `updated_at`, `created_at`. Default operator is `>=`. Value may be unix epoch (numeric), date (`YYYY-MM-DD`, compares per calendar day), or datetime string. Prefix form `gte:`, `gt:`, `lt:`, `lte:`, `eq:` is supported (e.g. `updated_at=gte:1763200000`). Unparseable value is silently ignored (no filter, full list). Server-timezone caveat for date-only values; use epoch. | `src:app/Filters/QueryFilters.php` `parseComparableDate`, `comparableDatetime`, `created_at`, `updated_at` (~L339-L450); OA parameters `created_at`/`updated_at` (~L23769-23796). Payment list in OA lists both (L12743-12744). |
| 5 | Expenses `updated_at` / `created_at` filter | confirmed | Same inherited `QueryFilters` methods (ExpenseFilters extends it and does not override). Gap: the OA expense params were not re-read individually. | `QueryFilters.php`; `src:app/Filters/ExpenseFilters.php` (no override) |
| 6 | Epoch precision | partly | Transformer emits `updated_at` as integer seconds, so `>=` on epoch seconds re-returns the boundary row. Sync should overlap by at least 1 s and de-duplicate by id and `updated_at`. | `PaymentTransformer.php` L121, `ExpenseTransformer.php` L160 |
| 7 | Page param, page size, `meta` shape | confirmed | `page` (default 1) and `per_page` (default 20, **capped at 5000**). Response `{ "data": [...], "meta": { "pagination": { total, count, per_page, current_page, total_pages, links } } }`. `links` carries `next`/`previous` only when present and is an empty list `[]` (not `{}`) when empty (PHP/Fractal); tolerate both. | `src:app/Http/Controllers/BaseController.php` `resolveQueryLimit()` L563, `IlluminatePaginatorAdapter` L649/L721; OA params `per_page_meta`/`page_meta` (~L23651) and schemas `Meta`/`Pagination` (~L26640) |
| 8 | `include` for payments | confirmed | Available: `client`, `invoices`, `type`, `credits`, `activities`. Default (always) includes: `paymentables`, `documents`. `include=invoices.client`, `invoices.credits` also handled by the filter. Comma separated. | `src:app/Transformers/PaymentTransformer.php` L29-L40; `PaymentFilters.php` `include()` L280 |
| 9 | `include` for expenses | confirmed | Available: `client`, `vendor`, `category`, `invoice`, `project`. Default: `documents`. Without `include`, `vendor_id`/`category_id`/`client_id` are present as hashed ids only. | `src:app/Transformers/ExpenseTransformer.php` L34-L47 |
| 10 | Deleted / archived visibility | partly | Entities carry `archived_at` (unix seconds, 0 if not archived) and `is_deleted`. A deleted row also has `archived_at` set (soft delete). `status` param accepts comma list `active`, `archived`, `deleted`; `is_deleted=true` returns only deleted rows. `QueryFilters::apply()` ends in `withTrashed()` with no default status clause, so source suggests a list with no `status` param can already include archived and deleted rows, but this was not run live. **Recommendation:** always send an explicit `status=active,archived,deleted` on sync lists so tombstones arrive, and read `is_deleted` / `archived_at` from each row. | `QueryFilters.php` `status()` L237-L262, `is_deleted()` L457, `apply()` tail; OA params `status` (~L23738), `is_deleted` (~L23797) |
| 11 | Payment refunded amount | confirmed | Payment has `amount`, `refunded`, `applied` (floats) plus `status_id` (`"1"` pending, `"2"` cancelled, `"3"` failed, `"4"` completed, `"5"` partially refunded, `"6"` refunded). Each `paymentables[]` row (default include) also has `amount` and `refunded` per invoice/credit. Net received = `amount - refunded`. Refund via `POST /api/v1/payments/refund`. | `PaymentTransformer.php` L113-L115, L133; `PaymentableTransformer.php` L36-L43; `Models/Payment.php` L112-L122; OA `/api/v1/payments/refund` (~L13138) |
| 12 | Webhook CRUD | confirmed | `/api/v1/webhooks` (list/create), `/api/v1/webhooks/{id}` etc. Webhook object: `id`, `event_id`, `target_url`, `format` (JSON or UBL), `rest_method` (post/put), `headers` (map of custom headers), `archived_at`, `is_deleted`, `created_at`, `updated_at`, `user_id`, `company_id`. | OA `/api/v1/webhooks` (~L11498) and `components/schemas/Webhook` (~L24874) |
| 13 | Webhook event IDs (payments, expenses) | confirmed | Payment: create 4, update 31, archive 32, restore 40, delete 12. Expense: create 15, update 16, archive 39, restore 47, delete 17. Names: `create_payment`, `update_payment`, `archive_payment`, `restore_payment`, `delete_payment`, same pattern for `_expense`. | `src:app/Models/Webhook.php` constants L58-L144, label map ~L186-L250 |
| 14 | Webhook payload | confirmed | HTTP body is the bare entity JSON from the entity's transformer (ArraySerializer, **no `data` wrapper**), same field set as the REST resource. Includes are controlled by the subscription. Verb post (default) or put. 10 s connect / 30 s timeout, `allow_redirects=false`, retries with backoff roughly 10 s, 30 s, 60 s, 3 min, 9 min. | `src:app/Jobs/Util/WebhookSingle.php` `handle()` L88-L116, `postData()` L119-L140, `backoff()` |
| 15 | Webhook signature | confirmed (absent) | **No HMAC/signature header.** Base headers are only `Content-Length`, `Accept: application/json`, `User-Agent: InvoiceNinja/<version> (+https://invoiceninja.com)` plus whatever the webhook's own `headers` map holds. Authenticity must come from a per-webhook secret header or secret path token configured via `headers`/`target_url`. | `WebhookSingle.php` `postData()` L121-L131 |
| 16 | Tags on payments and expenses | confirmed | `tags: [{id, name, color}]` on both. Filter `tag_ids` exists in the base filters. | `src:app/Transformers/EntityTransformer.php` `transformTags()` L67-L80; `PaymentTransformer.php` L139; `ExpenseTransformer.php` L171; `QueryFilters::tag_ids()` L750 |
| 17 | Custom fields on payments and expenses | confirmed | `custom_value1..4` (strings) on both, via `transformCustomValues`. `filter=` search matches them. | `PaymentTransformer.php` L128, `ExpenseTransformer.php` L159 |
| 18 | Hosted rate limits | partly | Header pair `X-RateLimit-Limit` / `X-RateLimit-Remaining` documented; 429 body `{"message":"Rate limit exceeded."}`. Self-hosted `api` limiter is 1000 req/min per IP and 1000/min per token (hosted may be configured differently; `Retry-After` is exposed in CORS). `/refresh` limiter 200/min per IP. | `src:app/Providers/RouteServiceProvider.php` `RateLimiter::for('api'|'refresh')`; OA `RateLimiterError`; hosted numbers **unconfirmed** (not published) |
| 19 | `*.invoicing.co` subdomains | partly | API host is `https://invoicing.co` (`hosted_ninja_url`). Per-company subdomains (`<name>.invoicing.co`, e.g. the default portal `invoiceninja.invoicing.co`) exist for client portals; a `check_subdomain` route exists. Admin SPA is `admin.invoicing.co`. Whether the API also answers on a company subdomain is **unconfirmed**; accept only `invoicing.co` for hosted unless a user supplies a custom base URL. | `src:config/ninja.php` (`app_domain`, `hosted_ninja_url`, `ninja_client_portal`, `app_urls`); `routes/api.php` `check_subdomain` |
| 20 | Incremental refresh | confirmed | `POST /api/v1/refresh?updated_at=<unix>` (also accepted in JSON body) returns company data changed since then; 0/absent = everything. Heavier than per-entity filters; not needed for payments/expenses. | OA `/api/v1/refresh` (L540) |
| 21 | Sorting | partly | `sort=<column>|asc|desc`-style (`sort_payments`, expense `sort` allows `amount`, `date`, `public_notes`, etc.). For stable paging while syncing, send `sort=updated_at|asc` (verify column acceptance at runtime). | `PaymentFilters.php` `sort()` L163; `ExpenseFilters.php` L255-L380 |

## Fixtures (`tests/FlowLedger.Integrations.Tests/Fixtures/InvoiceNinja/`)

- `ping.json`: 200 body, fake names.
- `ping-401.json`: despite the file name (set by the plan), this is the real unauthenticated body
  `{"message":"Invalid token"}`, which the server sends with **403**. Tests must assert status 403 (and tolerate 401).
- `payments-page.json`, `expenses-page.json`: schema-derived from the transformer field lists above, all values
  invented (`...Fake...` ids, `Example Co`). Row 2 of payments is partially refunded and tagged; row 2 of expenses is
  deleted (`is_deleted: true`, `archived_at` set) and tagged. `meta.pagination.links` is `[]` as PHP serialises it.
- All are matched by the existing `<None Include="Fixtures\**\*.json" CopyToOutputDirectory="PreserveNewest" .../>`
  glob in the test csproj, so no csproj change was needed.

## Open points to settle at runtime (against a real instance) before relying on them

1. Default list visibility with no `status` param (item 10).
2. Whether `sort=updated_at|asc` is accepted on payments and expenses (item 21).
3. Hosted API rate limits and whether company subdomains serve the API (items 18, 19).
4. Which status code a fronting reverse proxy or older self-hosted release returns for a bad token (the
   fingerprint tolerates 401 and 403; releases older than the one on `v5-stable` were not checked).
