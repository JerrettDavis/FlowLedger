# Invoice Ninja plugin foundation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship the pluggable integration contract, the hosted-mode host allowlist, and a connectable Invoice Ninja plugin (setup, test, disconnect), flag-off, as the foundation for reconcile and expense bridging.

**Architecture:** A new plugin abstraction (`IIntegrationPlugin` plus narrow capability interfaces and a registry) sits parallel to `IFinancialDataProvider` (ADR 0020 unchanged). Credentials reuse `provider_connections` with a per-plugin provider prefix and secret purpose supplied by a data-only descriptor. A directory-level host allowlist gates every user-supplied plugin URL in hosted mode, on top of the existing `IntegrationUrl` and pinned-socket guard.

**Tech Stack:** .NET (Application / Infrastructure / Api / Web layers), EF Core with migrations, xUnit, Blazor web UI, existing `SecretBox` AES-GCM envelope.

**Spec:** `docs/superpowers/specs/2026-12-31-invoice-ninja-and-plugin-integrations-design.md` (approved 2026-12-31). This plan covers spec slices 1–4 (contract, spike, allowlist, connection). Reconcile, expenses/tags, mirror and the QuickBooks adapter get their own plans after the spike.

## Global Constraints

- Everything ships **flag-off**: `InvoiceNinja__Enabled` defaults to `false`; plugin endpoints return 404/disabled when off.
- Layering: Application has no Infrastructure references (`FlowLedger.Architecture.Tests` enforce it). New public types are `internal` unless the public-API test says otherwise.
- Secrets are write-only and sealed with `SecretBox.SealV2(json, ring, SecretBox.Aad(tenantId, purpose, rowId))`; Invoice Ninja purpose string is `invoice-ninja`, provider name `InvoiceNinja-{userId:N}`, provider prefix `InvoiceNinja-`.
- Official seeded host: `https://invoicing.co`; the seed cannot be removed by request or operator action.
- Host approval is per `(pluginId, host)`, global across tenants. Host requests are tenant-scoped (tenants see only their own).
- Outbound requests: https only (non-household), no redirects, 20 s timeout, 256 KB response cap, pinned-socket public-address check, per ADR 0016.
- Allowlist is enforced at **save and on every request**. Revoked host puts connections in ADR 0018 `disconnected`, data kept.
- Every new tenant-scoped table: EF query filter on `TenantId`, entry in the RLS policies and `docs/security/column-encryption-inventory.md`, and a tenant-isolation test (follow `TenantScopeGuardTests` and `TenantIsolationWriteTests`).
- Repo caveats: CRLF churn with `dotnet format` (do not reformat whole files), CodeQL and E2E are required checks, branch from `main` (never commit to it), stage only files you changed (`.codex-quiltt-app/` is untracked and must not be added).

## Review Focus

- Host spelled with uppercase, trailing dot, IDN/punycode, `invoicing.co.evil.com`, `evil.com#@invoicing.co`, userinfo `invoicing.co@evil.com`: must resolve to the real host and only exact approved hosts match (Task 5).
- Approved host later resolves to a private/link-local address (DNS rebinding): request is refused at connect time (Task 7).
- Same host requested by two tenants simultaneously: one `integration_hosts` row, two tenant requests, no duplicate approvals (Task 6).
- Host revoked while a tenant is connected: connection moves to `disconnected`, token and data retained, no outbound call made (Task 7).
- Token with trailing whitespace/newline, an empty token, a token over 512 chars: rejected with a field error, never logged (Task 8).

---

### Task 1: Plugin contract and registry

**Files:**
- Create: `src/FlowLedger.Application/Features/Integrations/Plugins/IntegrationPlugin.cs`
- Create: `src/FlowLedger.Application/Features/Integrations/Plugins/PluginRegistry.cs`
- Test: `tests/FlowLedger.Application.Tests/Integrations/PluginRegistryTests.cs`

**Interfaces:**
- Produces:
  - `internal enum PluginAuthKind { ApiToken, OAuth2 }`
  - `[Flags] internal enum PluginCapabilities { None = 0, ImportTransactions = 1, ExportTransactions = 2, Reconcile = 4, MirrorDocuments = 8, InboundWebhooks = 16, ScheduledPull = 32 }`
  - `internal sealed record PluginDescriptor(string Id, string DisplayName, PluginAuthKind Auth, PluginCapabilities Capabilities, string ProviderPrefix, string SecretPurpose, IReadOnlyList<string> OfficialHosts, bool RequiresHostAllowlist)`
  - `internal interface IIntegrationPlugin { PluginDescriptor Descriptor { get; } }`
  - `internal interface IPluginConnection : IIntegrationPlugin { Task<PluginStatus> StatusAsync(CancellationToken ct); Task ConfigureAsync(PluginSetup setup, CancellationToken ct); Task<PluginTestResult> TestAsync(CancellationToken ct); Task DisconnectAsync(CancellationToken ct); }`
  - `internal sealed record PluginStatus(string PluginId, bool Enabled, bool Connected, string? Company, string? Host, string State, string? Message)` where `State` is one of `Disabled|NotConnected|Connected|NeedsAttention|HostPending`
  - `internal sealed record PluginSetup(string BaseUrl, string Token)`
  - `internal sealed record PluginTestResult(bool Ok, string? Company, string? Error)`
  - `internal interface IPluginRegistry { IReadOnlyList<PluginDescriptor> All { get; } PluginDescriptor? Find(string id); IPluginConnection? Connection(string id); PluginDescriptor? ByProvider(string providerName); }`
  - `internal sealed class PluginRegistry(IEnumerable<IIntegrationPlugin> plugins) : IPluginRegistry` (throws `InvalidOperationException` on duplicate `Id` or duplicate `ProviderPrefix`)
- Consumes: nothing.

- [ ] **Step 1: Write failing tests** in `PluginRegistryTests`: `Find_is_case_insensitive`, `Duplicate_ids_throw`, `Duplicate_provider_prefixes_throw`, `ByProvider_matches_prefix` (`"InvoiceNinja-abc"` → invoice-ninja descriptor, `"SimpleFIN-x"` → null), `Connection_returns_null_for_plugin_without_IPluginConnection`.
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Application.Tests --filter FullyQualifiedName~PluginRegistryTests` — expect compile failure/FAIL.
- [ ] **Step 3: Implement** the types above in the two files; registry builds a case-insensitive dictionary once in the constructor.
- [ ] **Step 4: Run** the same command — expect PASS; also run `dotnet test tests/FlowLedger.Architecture.Tests` — expect PASS.
- [ ] **Step 5: Commit** `feat(integrations): plugin contract and registry`.

### Task 2: Descriptor-driven secret purpose (rekey and re-encryption)

**Files:**
- Create: `src/FlowLedger.Infrastructure/Integrations/PluginSecretPurpose.cs`
- Modify: `src/FlowLedger.Infrastructure/TenantDirectory/TenantRekeyer.Data.cs:300,352`
- Modify: `src/FlowLedger.Infrastructure/DataSafety/SecretReencryptor.cs:67`
- Modify: `src/FlowLedger.Infrastructure/DependencyInjection.Connectors.cs` (register `IPluginRegistry` and a `QuickBooksPluginDescriptor` registration; keep existing QuickBooks registrations)
- Test: `tests/FlowLedger.Infrastructure.Tests/TenantDirectory/TenantRekeyTests.cs` (extend), `tests/FlowLedger.Infrastructure.Tests/Integrations/PluginSecretPurposeTests.cs`

**Interfaces:**
- Produces: `internal static class PluginSecretPurpose { public static string For(IPluginRegistry registry, string providerName, string fallback); }` returns the matching descriptor's `SecretPurpose`, else `fallback`. The three call sites use it in place of `StartsWith("QuickBooks-")`.
- Consumes: `IPluginRegistry.ByProvider` (Task 1). QuickBooks descriptor: `Id="quickbooks"`, `ProviderPrefix="QuickBooks-"`, `SecretPurpose="quickbooks-online"` (the existing `QuickBooksConnection.Purpose`), `Auth=OAuth2`, `RequiresHostAllowlist=false`. Add a minimal `QuickBooksPlugin : IIntegrationPlugin` exposing only the descriptor.

- [ ] **Step 1: Write failing tests**: `PluginSecretPurposeTests.Returns_descriptor_purpose_for_prefix` and `Falls_back_for_unknown_provider`; in `TenantRekeyTests` add `Rekey_round_trips_invoice_ninja_connection_secret` (seed a `provider_connections` row named `InvoiceNinja-<guid>` sealed with purpose `invoice-ninja`, rekey, assert plaintext still opens under the new ring).
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Infrastructure.Tests --filter "FullyQualifiedName~PluginSecretPurpose|FullyQualifiedName~TenantRekey"` — expect FAIL.
- [ ] **Step 3: Implement** `PluginSecretPurpose.For`, inject the registry into `TenantRekeyer` and `SecretReencryptor`, replace the three hard-coded branches, register the registry and QuickBooks plugin. Keep the QuickBooks existing tests green: no behaviour change for them.
- [ ] **Step 4: Run** the filter above plus `--filter FullyQualifiedName~QuickBooks` — expect PASS.
- [ ] **Step 5: Commit** `refactor(integrations): descriptor-driven secret purpose`.

### Task 3: Generic plugin endpoints and role matrix

**Files:**
- Create: `src/FlowLedger.Api/Endpoints/PluginEndpoints.cs`
- Modify: `src/FlowLedger.Api/Endpoints/IntegrationEndpoints.cs` (call `MapPluginEndpoints` inside the `/api/integrations` group; leave `/quickbooks` routes untouched)
- Modify: `src/FlowLedger.Api/Auth/TenantRoleMatrix.cs:59-61` (add the operation names below next to the QuickBooks ones)
- Test: `tests/FlowLedger.Api.Tests/Endpoints/PluginEndpointTests.cs`; role test alongside the existing matrix tests in `tests/FlowLedger.Api.Tests`

**Interfaces:**
- Produces routes under `/api/integrations/plugins` with names `ListPlugins` (GET `/`), `PluginStatus` (GET `/{pluginId}/status`), `SetupPlugin` (POST `/{pluginId}/setup` body `PluginSetup`), `TestPlugin` (POST `/{pluginId}/test`), `DisconnectPlugin` (POST `/{pluginId}/disconnect`). Writes use `RequireRateLimiting("write")`. Unknown plugin id → 404. Plugin without `IPluginConnection` → 404.
- Consumes: `IPluginRegistry` (Task 1).

- [ ] **Step 1: Write failing tests**: `List_returns_descriptors_for_enabled_plugins`, `Unknown_plugin_is_404`, `Setup_requires_authenticated_tenant_member`, and a matrix test asserting all five names are present in `TenantRoleMatrix` with the same minimum role as `SetupQuickBooks`.
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Api.Tests --filter "FullyQualifiedName~PluginEndpoint|FullyQualifiedName~RoleMatrix"` — expect FAIL.
- [ ] **Step 3: Implement** `PluginEndpoints` and the matrix entries. Map a plugin-thrown `PluginValidationException(string field, string message)` to a 422 validation problem on that field (define it in Application beside the contract).
- [ ] **Step 4: Run** the same filter — expect PASS.
- [ ] **Step 5: Commit** `feat(api): generic plugin endpoints`.

### Task 4: `external_links` table (many-to-many link model)

**Files:**
- Create: `src/FlowLedger.Infrastructure/Persistence/Entities/ExternalLink.cs`
- Modify: `src/FlowLedger.Infrastructure/Persistence/FlowLedgerDbContext.cs` (next to the `QuickBooksLink` mapping at line 170)
- Create: migration via `dotnet ef migrations add ExternalLinks` in `src/FlowLedger.Infrastructure/Persistence/Migrations/`
- Modify: `docs/security/column-encryption-inventory.md`; the tenant policy list the `QuickBooksLinks` migration/docs refer to
- Test: `tests/FlowLedger.Infrastructure.Tests/Persistence/ExternalLinkTests.cs`; extend `TenantScopeGuardTests.cs` and `tests/FlowLedger.Api.Tests/Security/TenantIsolationWriteTests.cs`

**Interfaces:**
- Produces: `internal sealed class ExternalLink { Guid Id; required Guid TenantId; required string PluginId; required string Scope; required string RemoteKind; required string RemoteId; required string LocalKind; required Guid LocalId; string? PayloadHash; DateTimeOffset LinkedAt }`, table `external_links`, columns snake_case as in `quickbooks_links`, `HasMaxLength` 40/100/40/100/40, tenant query filter, unique index on `(TenantId, PluginId, Scope, RemoteKind, RemoteId, LocalKind, LocalId)` and a non-unique index on `(TenantId, LocalKind, LocalId)`. Many-to-many on purpose: one payment can link several invoices and one deposit several payments.
- Consumes: none.

- [ ] **Step 1: Write failing tests**: `Same_remote_can_link_to_two_local_rows`, `Duplicate_exact_link_is_rejected`, `Other_tenant_cannot_read_or_write_links` (isolation tests extended to the new entity).
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Infrastructure.Tests --filter FullyQualifiedName~ExternalLink` — expect FAIL.
- [ ] **Step 3: Implement** entity, mapping and migration. Add RLS policy and inventory entry mirroring `quickbooks_links`.
- [ ] **Step 4: Run** the filter, `TenantScopeGuardTests` and `TenantIsolationWriteTests` — expect PASS.
- [ ] **Step 5: Commit** `feat(integrations): external_links table`.

### Task 5: API spike and fixtures (research task, no product code)

**Files:**
- Create: `docs/integrations/invoice-ninja-api-notes.md`
- Create: `tests/FlowLedger.Integrations.Tests/Fixtures/InvoiceNinja/*.json` (recorded or schema-derived responses: `ping.json`, `ping-401.json`, `payments-page.json`, `expenses-page.json`)

**Interfaces:** Produces the settled answers to the spec's unverified list, which Tasks 8+ and the follow-up reconcile plan consume.

- [ ] **Step 1: Read** `openapi/api-docs.yaml` on the `v5-stable` branch of `invoiceninja/invoiceninja` in chunks (it is ~1.2 MB) and, if available, call a demo instance (`https://demo.invoiceninja.com`) or a local `invoiceninja/invoiceninja` Docker instance with a test token.
- [ ] **Step 2: Record in the notes file**, each as confirmed/unconfirmed with the source: `/ping` response shape and the unauthenticated 401 body (this is the host-validation fingerprint), per-entity `updated_at`/`created_at` filters, page parameter and `meta` shape, `include` values (payments→invoices/client, expenses→category/vendor/client), deleted/archived visibility, refunded amount on payments, webhook event IDs/payload/signature, tags or custom fields on payments and expenses, hosted rate limits, and whether `*.invoicing.co` subdomains exist.
- [ ] **Step 3: Save fixtures** with all personal data scrubbed.
- [ ] **Step 4: Verify** `Test-Path` on each fixture and that the notes file has a row for every item in Step 2.
- [ ] **Step 5: Commit** `docs(integrations): Invoice Ninja API notes and fixtures`.

### Task 6: Host normalisation and allowlist store

**Files:**
- Create: `src/FlowLedger.Application/Features/Integrations/Hosts/IntegrationHost.cs` (normaliser and policy types)
- Create: `src/FlowLedger.Application/Features/Integrations/Hosts/IIntegrationHostStore.cs`
- Create: `src/FlowLedger.Infrastructure/TenantDirectory/DirectoryIntegrationHostStore.cs` (follow `DirectoryBillingStore` and the entity registration in `DirectoryEntities.cs`), plus directory migration per that store's existing migration convention
- Create: `src/FlowLedger.Infrastructure/Persistence/Entities/IntegrationHostRequest.cs` (tenant-scoped) and migration
- Test: `tests/FlowLedger.Application.Tests/Integrations/IntegrationHostTests.cs`, `tests/FlowLedger.Infrastructure.Tests/TenantDirectory/IntegrationHostStoreTests.cs`

**Interfaces:**
- Produces:
  - `internal static class IntegrationHost { public static bool TryNormalize(string? raw, out string? host, out string? error); }` returns `https://host[:port]` (lowercase, IDN to punycode, trailing dot removed, default port elided, no path/query), refusing non-https, IP literals, `localhost`, single-label hosts, `.local`/`.internal`/`.localhost`, userinfo, and non-default ports (a `allowNonDefaultPorts` option exists for operator use only).
  - `internal enum HostStatus { Official, Approved, Pending, Rejected, Revoked }`
  - `internal sealed record HostDecision(string PluginId, string Host, HostStatus Status, string? Reason, DateTimeOffset? DecidedAt)`
  - `internal interface IIntegrationHostStore { Task<HostDecision?> FindAsync(string pluginId, string host, CancellationToken ct); Task<HostDecision> RequestAsync(string pluginId, string host, CancellationToken ct); Task<IReadOnlyList<HostDecision>> MineAsync(string pluginId, CancellationToken ct); Task<IReadOnlyList<HostDecision>> PendingAsync(CancellationToken ct); Task DecideAsync(string pluginId, string host, HostStatus status, string? reason, CancellationToken ct); }`
  - Official hosts from each `PluginDescriptor.OfficialHosts` are returned as `Official` without a row; `DecideAsync` on an official host throws `InvalidOperationException`.
  - `RequestAsync` is idempotent per `(pluginId, host)`, records the requesting tenant in `integration_host_requests`, and enforces `MaxPendingPerTenant = 5` and `MaxRequestsPerTenantPerDay = 10` (throws `PluginValidationException("baseUrl", ...)`).
- Consumes: `PluginDescriptor.OfficialHosts` (Task 1).

- [ ] **Step 1: Write failing tests** (normaliser): `Uppercase_and_trailing_dot_normalise_to_invoicing_co`, `Lookalike_hosts_are_distinct` (`invoicing.co.evil.com`, `invoicing.co@evil.com`, `evil.com#@invoicing.co` → host is evil.com or error), `Refuses_ip_localhost_internal_http_and_ports`, `Punycode_is_normalised`. Store tests: `Official_host_is_approved_without_row`, `Official_host_cannot_be_decided`, `Two_tenants_requesting_same_host_share_one_decision`, `Pending_cap_is_enforced`, `Tenant_sees_only_own_requests`.
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Application.Tests --filter FullyQualifiedName~IntegrationHost` and the Infrastructure filter — expect FAIL.
- [ ] **Step 3: Implement** normaliser (use `Uri` + `IdnMapping`) and store.
- [ ] **Step 4: Run** both filters plus `TenantDirectoryIsolationTests` — expect PASS.
- [ ] **Step 5: Commit** `feat(integrations): host allowlist store`.

### Task 7: Host gate, validation probe and enforcement

**Files:**
- Create: `src/FlowLedger.Application/Features/Integrations/Hosts/IntegrationHostGate.cs`
- Create: `src/FlowLedger.Infrastructure/Integrations/HostProbe.cs`
- Modify: the plugin HTTP client factory registration in `DependencyInjection.Connectors.cs` (one named client per plugin whose handler is pinned-socket, no redirects, 20 s, 256 KB)
- Create: `src/FlowLedger.Api/Endpoints/PluginHostEndpoints.cs`
- Modify: `src/FlowLedger.Api/Auth/TenantRoleMatrix.cs` (names below)
- Test: `tests/FlowLedger.Application.Tests/Integrations/IntegrationHostGateTests.cs`, `tests/FlowLedger.Infrastructure.Tests/Integrations/HostProbeTests.cs`, `tests/FlowLedger.Api.Tests/Endpoints/PluginHostEndpointTests.cs`

**Interfaces:**
- Produces:
  - `internal sealed class IntegrationHostGate(IIntegrationHostStore store, IConfiguration config)` with `Task<HostGateResult> CheckAsync(PluginDescriptor plugin, string baseUrl, bool isHouseholdOwner, CancellationToken ct)`; `HostGateResult(bool Allowed, HostStatus? Status, string? Normalized, string? Reason)`. Rules: plugins with `RequiresHostAllowlist=false` are allowed; mode `IntegrationHosts:Mode=Open` allowed on self-hosted only (ignored when `SAAS_MODE` is true); household owner keeps the local-network exception; otherwise the host must be `Official` or `Approved`.
  - `internal interface IHostProbe { Task<HostProbeResult> ProbeAsync(string pluginId, string host, CancellationToken ct); }` / `HostProbeResult(bool Reachable, bool TlsValid, bool PublicAddressesOnly, bool Fingerprint, string? Detail)`. Invoice Ninja fingerprint comes from Task 5's notes.
  - Endpoints (names): `RequestPluginHost` POST `/api/integrations/plugins/{pluginId}/hosts` body `{ url }`; `MyPluginHosts` GET same path; operator-only `PendingPluginHosts` GET `/api/integrations/hosts/pending`, `DecidePluginHost` POST `/api/integrations/hosts/decide` body `{ pluginId, host, status, reason }`. Requesting runs the probe and stores its result on the request; approval stays operator-only unless `IntegrationHosts:AutoApprove=true` and every probe check passed.
  - Revocation: `DecideAsync(..., Revoked)` marks every `provider_connections` row for that plugin whose stored host matches as `NeedsAttention`/`disconnected` (no deletion) and raises the existing connection-attention alert for the owning tenants.
- Consumes: Tasks 1, 6.

- [ ] **Step 1: Write failing tests**: gate (`Official_allowed`, `Unlisted_denied_in_saas`, `Pending_denied`, `Open_mode_ignored_when_saas`, `Household_local_address_allowed_self_hosted_only`), probe (`Private_resolution_is_refused` using a fake resolver returning `10.0.0.5`, `Redirect_is_not_followed`, `Bad_certificate_fails`), endpoint (`Operator_only_can_decide`, `Request_is_rate_limited`, `Tenant_cannot_see_other_tenants_requests`, `Revoke_marks_connections_needs_attention_and_keeps_data`, `Rebinding_after_approval_blocks_request` using the fake resolver to flip an approved host to a private IP at request time).
- [ ] **Step 2: Run** `dotnet test tests --filter "FullyQualifiedName~IntegrationHostGate|FullyQualifiedName~HostProbe|FullyQualifiedName~PluginHostEndpoint"` per project — expect FAIL.
- [ ] **Step 3: Implement** gate, probe, endpoints, role-matrix names (operator operations use the highest tenant/operator role the matrix already defines for setup tooling) and revocation.
- [ ] **Step 4: Run** the same filters — expect PASS.
- [ ] **Step 5: Commit** `feat(integrations): host gate, probe and revocation`.

### Task 8: Invoice Ninja client and connection

**Files:**
- Create: `src/FlowLedger.Infrastructure/InvoiceNinja/InvoiceNinjaClient.cs`, `InvoiceNinjaConnection.cs`, `InvoiceNinjaPlugin.cs`, `InvoiceNinjaOptions.cs`
- Modify: `src/FlowLedger.Infrastructure/DependencyInjection.Connectors.cs` (register options with `ValidateOnStart`, named HTTP client `invoice-ninja` with the call guard, `InvoiceNinjaConnection` as `IPluginConnection`)
- Test: `tests/FlowLedger.Infrastructure.Tests/InvoiceNinja/InvoiceNinjaClientTests.cs`, `InvoiceNinjaConnectionTests.cs`

**Interfaces:**
- Produces:
  - `InvoiceNinjaOptions { bool Enabled = false; }` bound from `InvoiceNinja`.
  - `internal sealed class InvoiceNinjaClient(HttpClient http)` with `Task<InvoiceNinjaPing> PingAsync(string baseUrl, string token, CancellationToken ct)`; sends `X-API-TOKEN` and `X-Requested-With: XMLHttpRequest` to `{baseUrl}/api/v1/ping`; `InvoiceNinjaPing(string Company, string? User)`; 401 → `BooksConnectionException`-style `PluginValidationException("token", "Invoice Ninja rejected this token.")`; 429/5xx map to the ADR 0018 vocabulary.
  - `InvoiceNinjaPlugin` descriptor: `Id="invoice-ninja"`, `DisplayName="Invoice Ninja"`, `Auth=ApiToken`, `Capabilities=None` for now, `ProviderPrefix="InvoiceNinja-"`, `SecretPurpose="invoice-ninja"`, `OfficialHosts=["https://invoicing.co"]`, `RequiresHostAllowlist=true`.
  - `InvoiceNinjaConnection : IPluginConnection`, state sealed as `{ Owner, BaseUrl, Token, Company }` JSON in `provider_connections` (`ProviderName="InvoiceNinja-{userId:N}"`, same `BridgeSecrets` column and AAD scheme as `QuickBooksConnection`). `ConfigureAsync` order: validate token (non-empty, trimmed, ≤512, no whitespace) → `IntegrationUrl.TryValidate` → `IntegrationHostGate.CheckAsync` → `PingAsync` → seal and save. `TestAsync` re-pings. `DisconnectAsync` deletes the row's secrets (Invoice Ninja has no token revocation call; tell the user to delete the token in Invoice Ninja). `StatusAsync` never returns the token.
- Consumes: Tasks 1, 2, 6, 7 and the Task 5 notes/fixtures.

- [ ] **Step 1: Write failing tests**: client (`Ping_sends_required_headers`, `Ping_401_is_token_error`, `Ping_429_is_rate_limited`, `Response_over_256KB_is_refused`) using the Task 5 fixtures; connection (`Configure_stores_sealed_secret_and_status_never_contains_token`, `Configure_rejects_unapproved_host_in_saas`, `Configure_rejects_token_with_whitespace_empty_or_513_chars`, `Token_is_not_in_logs_or_exceptions`, `Disabled_option_blocks_everything`, `Revoked_host_blocks_requests_without_calling_http`, `Disconnect_removes_secret_and_keeps_links`, `Other_tenants_row_is_unreachable`).
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Infrastructure.Tests --filter FullyQualifiedName~InvoiceNinja` — expect FAIL.
- [ ] **Step 3: Implement** client, plugin, connection and DI wiring; follow `QuickBooksConnection` for sealing, loading and the tenant/user checks.
- [ ] **Step 4: Run** the filter plus `ConnectorCallGuardWiringTests` and the Architecture tests — expect PASS.
- [ ] **Step 5: Commit** `feat(invoice-ninja): client and connection`.

### Task 9: Web wizard and docs

**Files:**
- Create: `src/FlowLedger.Web/Components/Integrations/InvoiceNinjaPanel.razor` (+ code-behind if the project uses it; place per `WebComponentPlacementTests`)
- Modify: `src/FlowLedger.Web/ApiClient/ApiModels.cs` and the API client for the plugin and host endpoints
- Modify: the Integrations page that hosts `QuickBooksPanel` to render a generic plugin card list
- Create: `docs/invoice-ninja.md`; modify `docs/architecture/connectors.md` (link) and `docs/adr/0025-integration-plugins.md` (ADR: contract, why parallel to ADR 0020, host allowlist)
- Test: `tests/FlowLedger.Web.Tests/Components/InvoiceNinjaPanelTests.cs`; E2E smoke deferred to the follow-up plan

**Interfaces:**
- Consumes: Task 3 and 7 endpoints. Panel states: Disabled (hidden), NotConnected (URL and token fields, Official-host shortcut button "Use invoicing.co"), HostPending (status of the user's request with reason when rejected), Connected (company, host, Test, Disconnect).

- [ ] **Step 1: Write failing tests** (bUnit like `QuickBooksPanelTests`): `Unlisted_host_offers_Submit_for_validation`, `Official_host_connects_directly`, `Pending_shows_status_and_hides_token_field`, `Token_input_is_password_type_and_never_rendered_back`, `Disabled_hides_card`.
- [ ] **Step 2: Run** `dotnet test tests/FlowLedger.Web.Tests --filter FullyQualifiedName~InvoiceNinjaPanel` — expect FAIL.
- [ ] **Step 3: Implement** panel, API client methods and docs. Docs: how to create an API token (Settings > Account Management > Integrations > API tokens), https requirement, `InvoiceNinja__Enabled`, `IntegrationHosts__Mode|AutoApprove`, and the validation-request flow for self-hosted instances.
- [ ] **Step 4: Run** the Web test filter and the full build: `dotnet build` — expect PASS; run the whole suite `dotnet test` before opening the PR.
- [ ] **Step 5: Commit** `feat(web): Invoice Ninja setup panel and docs`.

---

## Self-review notes

- **Spec coverage:** contract and registry (T1), descriptor-driven rekey/re-encryption and role matrix (T2, T3), `external_links` (T4), spike (T5), allowlist with request flow, probe, operator review, enforcement and revocation (T6, T7), connection and `/ping` test (T8), wizard and docs (T9). Deferred to follow-up plans: reconcile, expenses/tags, master data, mirror, scheduled pull/webhooks, QuickBooks adapter.
- **Consistency:** `PluginDescriptor`, `IPluginRegistry`, `IPluginConnection`, `PluginSetup`, `PluginValidationException`, `IIntegrationHostStore`, `IntegrationHostGate` are defined once (T1, T3, T6, T7) and used with those names later. `PluginValidationException` is introduced in T3 but used from T6, so T3 must precede T6.
- **Open items the implementer must settle with the owner:** the operator role name for host decisions, and whether `*.invoicing.co` hosts should be official (answered by the T5 notes).
