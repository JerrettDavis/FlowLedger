# FlowLedger

[![CI](https://github.com/JerrettDavis/FlowLedger/actions/workflows/ci.yml/badge.svg)](https://github.com/JerrettDavis/FlowLedger/actions/workflows/ci.yml) [![Nightly](https://github.com/JerrettDavis/FlowLedger/actions/workflows/nightly.yml/badge.svg)](https://github.com/JerrettDavis/FlowLedger/actions/workflows/nightly.yml) [![CodeQL](https://github.com/JerrettDavis/FlowLedger/actions/workflows/security.yml/badge.svg)](https://github.com/JerrettDavis/FlowLedger/actions/workflows/security.yml)

> Know where your money went, where it is going, and when your plans become possible.

FlowLedger is a FOSS-first, self-hostable, cloud-native personal finance platform for forecasting, budgeting, asset tracking, transaction intelligence, and extensible money workflows.

## What it looks like

> Screenshots use 100% synthetic demo data — no real account numbers, no real names, no PII.

![Dashboard with cash balances, spending, and upcoming flows](docs/assets/screenshots/dashboard.png)
*Dashboard — balance projection chart, summary cards, upcoming flows*

![Accounts grouped by type](docs/assets/screenshots/accounts.png)
*Accounts — 6 demo accounts across checking, savings, credit, investment, and mortgage*

![Transactions grid](docs/assets/screenshots/transactions.png)
*Transactions — multi-month history with categories, merchants, and filtering*

![Forecasts chart](docs/assets/screenshots/forecast.png)
*Forecasts — projected running balance with low-water-mark detection*

See the [full user guide](docs/user-guide.md) for all pages including Money Plan and Recurring Flows.
New here? Follow the [first-30-minutes onboarding and FAQ](docs/onboarding.md), then see the
[advanced user guide](docs/user-guide-advanced.md) (Spending, Categories, Rules, Budgets, Goals,
Debt, Investments, Reports, Ask, Bill Sheet, Data & Backups, Linked logins).
Operators inviting other people: work through the [onboarding checklist](docs/self-hosting/onboarding-checklist.md) first.

---

## What it does

FlowLedger combines four traditionally separate tools into one system:

1. A spreadsheet-like temporal money plan.
2. A Mint/Simplifi-style transaction and account aggregator.
3. An asset, debt, net-worth, and savings planner.
4. An extensible workflow platform for financial automation.

## License

[AGPL-3.0-only](./LICENSE) — free and open source. The self-hosted version is first-class, not a crippled community edition.

AGPL section 13 note for operators: if you modify FlowLedger and let users interact with it over a network, you must offer those users the corresponding source of your modified version. Running unmodified releases carries no extra obligation. Third-party licences are listed in [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md).

## Tech stack

| Layer | Technology |
|---|---|
| Runtime | .NET 10, C# 14, ASP.NET Core 10 |
| Orchestration | .NET Aspire 13.4 |
| Frontend | Blazor Web App (interactive auto), MudBlazor 9 |
| API | ASP.NET Core Minimal APIs, vertical slices |
| Database | PostgreSQL 15+ only (EF Core 10 + Npgsql); no SQLite or other engines |
| Cache / locks | Redis |
| Scheduler | Quartz.NET |
| Identity / Auth | External OIDC provider for the Web UI sign-in (see [multi-user-auth](docs/self-hosting/multi-user-auth.md)); API key between services. OpenIddict is not used (ADR 0001) |
| Testing | xUnit, FluentAssertions, Testcontainers, Playwright E2E, TinyBDD, PatternKit.Core (dogfooded) |
| Observability | OpenTelemetry, Aspire dashboard |
| Security | CodeQL, Dependabot, SCA via dotnet list package --vulnerable |
| CI / CD | GitHub Actions |

## Prerequisites

- [.NET 10 SDK](https://dot.net/download)
- [Docker Desktop](https://www.docker.com/products/docker-desktop) (or Podman)

## Quick start

### Development (Aspire inner loop)

The fast inner loop. Orchestrates API, Worker, Web, Postgres, and Redis with service discovery and a dashboard.

```powershell
dotnet run --project src/FlowLedger.AppHost
```

Open the Aspire dashboard at `https://localhost:15888` to see all services and their logs.

| URL | Purpose |
|---|---|
| https://localhost:15888 | Aspire dashboard |
| https://localhost:5001 | FlowLedger API |
| https://localhost:5002 | FlowLedger Web |

### Full Stack (Docker Compose, self-hosting / E2E)

```bash
cp .env.example .env          # edit POSTGRES_PASSWORD at minimum
docker compose --profile full up --build
```

See [docs/self-hosting/docker-compose.md](docs/self-hosting/docker-compose.md) for the complete guide.

## Run tests

All tests except E2E (which require the full stack running):

```bash
dotnet test FlowLedger.slnx --filter "Category!=E2E" --configuration Release
```

**Test suite:** ~499+ passing tests across unit, integration, BDD, and performance categories.

See [docs/development/testing.md](docs/development/testing.md) for detailed testing guide.

## Architecture

FlowLedger uses a modular monolith with vertical slice feature organization and clean architecture dependency direction.

```
src/
  FlowLedger.AppHost/          # Aspire orchestration
  FlowLedger.ServiceDefaults/  # Shared OpenTelemetry, health checks, service discovery
  FlowLedger.Api/              # ASP.NET Core Minimal API (vertical slices)
  FlowLedger.Web/              # Blazor Web App (server)
  FlowLedger.Worker/           # Background worker host (Quartz jobs)
  FlowLedger.Application/      # Vertical slice handlers, validators
  FlowLedger.Domain/           # Domain model, aggregates, value objects, events
  FlowLedger.Infrastructure/   # EF Core, Npgsql, Redis, object storage
  FlowLedger.SharedKernel/     # Shared interfaces (ITenantContext, IObjectStorage, etc.)
  FlowLedger.Integrations.SimpleFin/  # SimpleFIN Bridge connector
  FlowLedger.Integrations.Quiltt/     # Quiltt embedded connector
  FlowLedger.Integrations.Mx/         # MX financial data aggregation boundary
  FlowLedger.Integrations.Simulated/  # Demo data provider
  FlowLedger.Plugins.Abstractions/  # Plugin surface interfaces

tests/
  FlowLedger.Domain.Tests/
  FlowLedger.Application.Tests/
  FlowLedger.Architecture.Tests/
```

Dependency direction (enforced by architecture tests):

```
Web / Api / Worker -> Application -> Domain
Infrastructure -> Application abstractions + Domain
Integrations -> Application abstractions + Domain contracts (never the reverse)
```

## Status

**Phases 1–8 complete.** All core features implemented and verified green.

| Phase | Status | Coverage |
|---|---|---|
| 0 — Repo foundation | ✅ Complete | Aspire, CI, multi-run modes |
| 1 — Core domain | ✅ Complete | Money, Account, Transaction, RecurringFlow domain model |
| 2 — Persistence & APIs | ✅ Complete | EF Core, Npgsql, CRUD endpoints |
| 3 — Money Plan | ✅ Complete | Spreadsheet view, running balances, row statuses |
| 4 — Forecasting | ✅ Complete | Deterministic forecast engine, goal affordability |
| 5 — Imports & matching | ✅ Complete | RFC-4180 CSV, transaction matching |
| 6 — Goals & reports | ✅ Complete | Savings goal tracking, low-water marks, overdraft warnings |
| 7 — Bank connectors | ✅ Complete | MX, SimpleFIN Bridge and Quiltt aggregation, feature-flagged |
| 8 — Final release | ✅ Complete | Performance gates, security CI, docs, full green sweep |

## Bank connectors

By default, FlowLedger uses simulated (fake) bank data — no credentials needed. Three real connectors are available, chosen by configuration (more than one can be on at once). Full guide: [docs/architecture/connectors.md](docs/architecture/connectors.md).

| Connector | Enable with | Best for |
|---|---|---|
| **SimpleFIN Bridge** | `SimpleFin__Enabled=true` and `Secrets__EncryptionKey` on the API and worker | [Follow the illustrated setup guide](docs/simplefin-setup.md) to connect your own Bridge and verify your first sync. |
| **Quiltt** | `Quiltt__Enabled=true` + keys ([ADR 0017](docs/adr/0017-quiltt-embedded-connector.md)) | Multi-user installs: every user links banks inside the app |
| **MX** | `Mx__Enabled=true`, `Mx__ApiKey`, `Mx__ClientId`, `Mx__BaseUrl`, `Mx__WebhookSecret` ([MX guide](docs/architecture/mx-integration.md)) | A direct MX contract. Household tenant only |

### Deployment and provider fees

When you self-host with your own SimpleFIN Bridge, Quiltt or MX account, FlowLedger does not charge you. The provider sets its own prices and handles payments directly.

Set the same flags on the API, web and worker hosts, then restart them. Both default to `false`. Setting both to `true` stops startup.

| Setting | Behavior |
| --- | --- |
| `FOSS_MODE=true` | Disables app billing, subscription checks and payment setup even with saved Stripe settings. |
| `SAAS_MODE=true` | Enables hosted wording and payment setup. SimpleFIN remains available for testing and licensed installations. Without a payment provider, checkout and paid gates stay off. |
| Neither true | Defaults to FOSS without a provider. Existing configured deployments retain their `Billing__Mode` setting. |

Paid features still require `Billing__Mode=Enabled`, the tenant directory and valid Stripe configuration. The open-signup Compose overlay derives a presence flag from the Stripe key for web and worker. When supplying credentials separately or through persisted API setup, set `Billing__ProviderConfigured=true` on web and worker and match the API billing mode. Keep Stripe secrets on the API only. Signup policy is independent of both flags.

With SimpleFIN, a bank that needs re-authentication (the Bridge reports "needs attention") shows a **Reconnect** badge, and if Home Assistant sharing is on you get a `connection_attention` notification so you know to reconnect it at the Bridge.

## QuickBooks Online

Self-hosters can open **Integrations → Set up QuickBooks** to register their own Intuit app, authorize a company, and review posted transactions for import or export. Follow the [QuickBooks Online setup guide](docs/quickbooks-online.md) for sandbox and production instructions.

## Self-hosting & production

- Docker Compose setup: [docs/self-hosting/docker-compose.md](docs/self-hosting/docker-compose.md)
- Production hardening, TLS, and secret rotation: [docs/self-hosting/production.md](docs/self-hosting/production.md)
- Database operations (TLS, pooling, RPO/RTO, Postgres major upgrade): [docs/self-hosting/database.md](docs/self-hosting/database.md)
- Backups and recovery: [docs/self-hosting/backups-and-recovery.md](docs/self-hosting/backups-and-recovery.md)
- Operator runbook index (every operator workflow, its wizard step, command and doc): [docs/self-hosting/runbook-index.md](docs/self-hosting/runbook-index.md)
- Runbooks (incident, key rotation, restore, provider outage, SLO notes): [docs/runbooks/](docs/runbooks/incident-response.md)
- Architecture decisions: [docs/adr/](docs/adr/README.md)
- Upgrading and rolling back: [docs/self-hosting/upgrading.md](docs/self-hosting/upgrading.md)
- Service objectives and capacity: [docs/self-hosting/slo-and-capacity.md](docs/self-hosting/slo-and-capacity.md)
- Observability and sample alerts: [docs/self-hosting/observability.md](docs/self-hosting/observability.md)

## Security & privacy

- [Threat model](docs/security/threat-model.md) and [SECURITY.md](./SECURITY.md)
- [Data inventory, retention and subprocessors](docs/privacy/data-inventory-and-retention.md)
- Runbooks: [incident response](docs/runbooks/incident-response.md), [key rotation](docs/runbooks/key-rotation.md), [restore](docs/runbooks/restore.md), [tenant deletion](docs/runbooks/tenant-deletion.md), [provider outage](docs/runbooks/provider-outage.md)
- [Changelog](CHANGELOG.md)

## Contributing

See [CONTRIBUTING.md](./CONTRIBUTING.md).

Before your first commit, install the pre-commit hooks to prevent secrets from being committed:

```bash
pip install pre-commit && pre-commit install
```

See [Secret Scanning Setup](docs/development/secret-scanning.md) for how to install the pre-commit hooks required before contributing.

## Security

See [SECURITY.md](./SECURITY.md) for the vulnerability disclosure policy, the [threat model](docs/security/threat-model.md) and the
[data inventory and retention](docs/privacy/data-inventory-and-retention.md) (including what cannot yet be deleted).

Secret-leak prevention (pre-commit hooks + CI scanning) is documented in [docs/development/secret-scanning.md](docs/development/secret-scanning.md).
