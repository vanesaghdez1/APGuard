# AP Guard

**Stops wrong or fraudulent supplier invoices before you pay them.**

AP Guard reads incoming invoices with AI, checks them against the data your ERP already has
(vendors, purchase orders, goods receipts, payment history), and holds the ones that would cost you money:

| Check | Example |
|---|---|
| Duplicate invoice | "Possible duplicate of invoice #INV-5001 (status Approved)" |
| Price above PO | "Billed $0.52/unit, PO-1001 agreed $0.45 (+15.6%)" |
| Billed more than received | "Billed 30 boxes; received 80, earlier invoices already billed 60 (20 left)" |
| Charge not on the PO | "'Freight and handling' (120.00) has no SKU and is not on PO-1002" |
| Bank account changed | "Account ending 7777 does not match the vendor's verified account" |
| Currency differs from PO | "Invoice is in EUR but PO-1001 is in USD" |
| Totals don't add up | "Subtotal + tax = $522.00, total says $600.00" |
| Unknown vendor / missing PO | "Vendor is not registered" |

Clean invoices are approved automatically. Held invoices show exactly how much money is at risk and why,
next to the original document, and a reviewer can correct fields, approve, reject or export them.

> **It plugs into an existing .NET + SQL Server system without rewriting it.**
> The `erp` schema stands in for a legacy ERP database; AP Guard only reads from it and writes to its own `ap` schema.

## Architecture

```
React (Vite)  ──HTTP──►  ASP.NET Core 10 API ──► SQL Server / Azure SQL
                              │                    ├─ erp.*  (existing ERP data, read-only)
                              │                    └─ ap.*   (invoices, findings, audit)
  upload ─┐                   ├─► in-process queue ─► worker
  email ──┴─► intake ─────────┘                          ├─► Claude API (PDF/image → strict JSON)
                                                         └─► Rules engine (pure C#, unit tested)
                              ├─► file storage (local disk / Azure Blob)
                              ├─► export (CSV drop folder for a legacy ERP / QuickBooks Online bills)
                              └─► outgoing webhooks (HMAC-signed, on every status change)
```

- **AI does only the reading.** Claude extracts the printed values into a strict JSON schema
  (structured outputs), and is told never to correct numbers, so the rules can catch real errors.
- **Business rules are plain C#** in `APGuard.Core`, with no database or AI dependency, so every rule is unit-tested.
  References (tax ids, PO and invoice numbers, SKUs, accounts) are compared ignoring case, spaces and punctuation.
- **Three-way match**: quantities are checked against what the warehouse received *minus what earlier invoices already billed*.
- **Asynchronous processing**: upload returns immediately; a background worker processes the queue.
  Invoices left queued or half-processed by a restart are picked up again on startup.
- **Audit trail** for every extraction, correction and decision, with the reviewer's name.

```
src/
  APGuard.Core/            Domain entities, rules engine, extraction contract
  APGuard.Infrastructure/  EF Core + migrations, Claude extractor, intake (upload/email), storage,
                           export (CSV, QuickBooks), webhooks, invoice processor
  APGuard.Api/             Minimal API endpoints; serves the built UI in production
tests/
  APGuard.Tests/           Rules unit tests + end-to-end API tests (SQLite, fake extractor)
tools/
  APGuard.Eval/            Synthetic invoice set + extraction accuracy / cost / latency report
web/                       React + TypeScript UI (list, dashboard, side-by-side review screen)
infra/main.bicep           Azure: App Service (container), Azure SQL, Blob Storage, Container Registry
.github/workflows/         CI (build, tests, oracle eval, migrations check, image) and manual deploy
```

## Run it locally

Requirements: .NET 10 SDK, Node 20+, Docker, and an Anthropic API key.

```bash
docker compose up -d                 # SQL Server on localhost:1433
export ANTHROPIC_API_KEY=sk-ant-...  # PowerShell: $env:ANTHROPIC_API_KEY="sk-ant-..."
dotnet run --project src/APGuard.Api # API on http://localhost:5080 (applies migrations, seeds demo data)
cd web && npm install && npm run dev # UI on http://localhost:5173 (proxies /api to the API)
```

Without an API key the app still runs: uploads end as **Failed**, and a reviewer can type the fields in
by hand on the review screen, which runs the same checks.

> If you ran an earlier version that created the database with `EnsureCreated`, drop it once
> (`docker compose down -v`) so the migrations can create it.

The demo database is seeded with two fictional vendors, two purchase orders (one with a short delivery),
and one already-approved invoice, so every check has something to catch.

### Tests

```bash
dotnet test
```

Rules unit tests plus end-to-end tests that drive the real API (upload → worker → rules → review → export → webhooks,
restart recovery) on SQLite with a fake extractor. No API key or SQL Server needed.

### Run it in a container

```bash
docker build -t apguard .
docker run -p 8080:8080 -e ANTHROPIC_API_KEY=... \
  -e "ConnectionStrings__ApGuard=Server=host.docker.internal,1433;Database=APGuard;User Id=sa;Password=ApGuard_Dev_2026!;TrustServerCertificate=True" \
  apguard
```

## Measuring extraction quality

`tools/APGuard.Eval` holds 13 synthetic invoices (clean, each kind of problem, two problems at once,
messy formatting, Spanish with dd/MM/yyyy dates). Each PDF is drawn from its own ground truth, so the
document and the expected answer cannot disagree.

```bash
dotnet run --project tools/APGuard.Eval -- generate          # writes eval/invoices/*.pdf + truth.json
dotnet run --project tools/APGuard.Eval -- run --oracle      # checks the rules and harness (free)
dotnet run --project tools/APGuard.Eval -- run               # real extraction with claude-opus-5-5, effort medium
dotnet run --project tools/APGuard.Eval -- run --model claude-sonnet-5-5 --effort low
```

The report (`eval/results/*.md` and `.json`) gives field-level accuracy, whether each invoice got the right
decision (expected checks fired, nothing else), latency (median, p90) and cost per document at list prices.

## API

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/invoices` | Upload one or more files (multipart, field `files`; PDF/PNG/JPG/WebP/GIF, 20 MB each) |
| GET | `/api/invoices?status=OnHold&search=acme` | List invoices |
| GET | `/api/invoices/{id}` | Detail with lines, findings and audit trail (bank account shown as last 4 digits only) |
| GET | `/api/invoices/{id}/document` | The original file, for the preview |
| PUT | `/api/invoices/{id}` | Correct extracted fields and lines; rules run again |
| POST | `/api/invoices/{id}/approve` · `/reject` | Reviewer decision (approving accepts the open findings) |
| POST | `/api/invoices/{id}/reprocess` | Read the document again |
| POST | `/api/invoices/{id}/export` · `/api/invoices/export` | Export one / all approved invoices |
| GET | `/api/dashboard` | Counts, money stopped by rule, extraction cost and latency |
| GET | `/health` | Health check (includes the database) |

The acting user for the audit trail comes from `X-MS-CLIENT-PRINCIPAL-NAME` (set by Azure App Service
Authentication) or, locally, the `X-User` header the UI sends from the "Reviewer" box.

## Configuration

| Setting | Purpose |
|---|---|
| `ConnectionStrings:ApGuard` | SQL Server connection |
| `ANTHROPIC_API_KEY` (env only) | Claude API key |
| `Claude:Model` / `Claude:Effort` | Default `claude-opus-5-5`, `medium`. Requests opt into server-side refusal fallbacks. |
| `Rules:PriceTolerancePercent` | How far above the PO price is tolerated (default 2) |
| `Storage:Provider` | `Local` (default, `Storage:Root`) or `AzureBlob` (`Storage:ConnectionString`, `Storage:Container`) |
| `Export:Target` | `Csv` (default; one file per invoice in `Export:CsvFolder`) or `QuickBooks` |
| `QuickBooks:*` | `Environment` (sandbox/production), `ClientId`, `ClientSecret`, `RealmId`, `RefreshToken`, `ExpenseAccountId`, optional `TaxAccountId`, `VendorMap` (tax id → QBO vendor id; otherwise looked up by name). Rotated refresh tokens are stored in `ap.IntegrationSettings`. |
| `Webhooks:Endpoints` | List of `{ Url, Secret, Events[] }`. Events: `invoice.received`, `.held`, `.approved`, `.rejected`, `.exported`, `.failed`. Body is JSON; `X-APGuard-Signature: sha256=<hex HMAC of the raw body>`. |
| `Email:*` | `Enabled`, `Host`, `Port`, `UseSsl`, `User`, `Password` (env), `Folder`, `ProcessedFolder`, `PollSeconds`, `AllowedSenderDomains`. Every PDF/image attachment becomes an invoice. |
| `Database:MigrateOnStartup` / `Database:SeedDemoData` | Apply migrations at startup (default true) / seed demo ERP data (default: Development only) |

Secrets (`ANTHROPIC_API_KEY`, `QuickBooks__ClientSecret`, `Email__Password`, webhook secrets) belong in
environment variables or Key Vault, never in `appsettings.json`.

## Deploy to Azure

```bash
az group create -n apguard-rg -l eastus2
az deployment group create -g apguard-rg -f infra/main.bicep \
  -p sqlAdminPassword='<strong password>' anthropicApiKey='<key>'
```

Then set the repository variables `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`
(an app registration with a federated credential for GitHub OIDC), `AZURE_RESOURCE_GROUP`, `ACR_NAME`
and `WEBAPP_NAME` (from the deployment outputs) and run **Deploy to Azure** from the Actions tab.
Turn on App Service Authentication (Microsoft Entra ID) on the web app so only your staff can sign in.

## Not done yet

- Sign-in inside the app itself (today it relies on App Service Authentication in Azure; locally there is none).
- The QuickBooks exporter, email intake and Azure deployment are written and compile, but have not been run
  against a real QuickBooks sandbox, mailbox or Azure subscription.
- The extraction eval has only been run in oracle mode; run it with an API key to get real accuracy and cost numbers.
- One worker processes invoices one at a time in-process; at higher volume, move the queue to Azure Service Bus.
