# Attendance Management System

A multi-tenant SaaS attendance system. Companies manage their employees, and employees clock in and out. **Every Clock In and Clock Out timestamp comes from an external Europe/Zurich time API (TimeAPI.io).** No browser, server, database or cached clock is ever used as an attendance timestamp; if the provider fails, nothing is recorded.

The first customer is in Zurich. The data is designed to feed payroll later; payroll calculation itself is out of scope.

| Document | Contents |
|---|---|
| [DECISIONS.md](DECISIONS.md) | Architectural decisions, alternatives, trade-offs, edge cases, known limitations |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | Requirements, assumptions, acceptance criteria, requirement-to-test traceability |
| [docs/PERFORMANCE.md](docs/PERFORMANCE.md) | Bounded load verification: workload, measured results, invariants, limitations |
| [docs/AI_COLLABORATION.md](docs/AI_COLLABORATION.md) | How AI assistance and human review were used |
| [CLAUDE.md](CLAUDE.md) | Guidance for AI coding agents working in this repository |
| [.claude/plans/](.claude/plans/) | The approved implementation plan (Revision 2 is authoritative) |

## Contents

- [Architecture](#architecture)
- [Prerequisites](#prerequisites)
- [Quick start (Docker)](#quick-start-docker-one-command)
- [Development (hot reload)](#development-hot-reload)
- [Demo accounts](#demo-accounts-development-seed-only)
- [Using the application](#using-the-application)
- [Database configuration and migrations](#database-configuration-and-migrations)
- [Configuration reference](#configuration-reference)
- [API overview](#api-overview)
- [Tests and CI](#tests-and-ci)
- [Production readiness](#production-readiness)
- [Troubleshooting](#troubleshooting)

## Architecture

```
frontend/                      React 19 + TypeScript (Vite). Same-origin calls to /api via the Vite proxy.
src/Attendance.Domain          Entities and invariants (WorkShift, Employee, Company), Zurich time rules. No dependencies.
src/Attendance.Application     Use cases (AttendanceService, EmployeeAdminService) and ports. No EF Core, no HTTP.
src/Attendance.Infrastructure  EF Core (SQL Server), ASP.NET Core Identity stores, TimeAPI.io client.
src/Attendance.Api             Minimal API endpoints, cookie auth, antiforgery, ProblemDetails, DI composition.
tests/Attendance.UnitTests     Domain, application and time-provider tests (stub HTTP handler).
tests/Attendance.IntegrationTests  Real SQL Server 2022 via Testcontainers; fake time source.
```

**Clock In / Clock Out flow:**

1. A read-only pre-check rejects obvious conflicts without calling the provider.
2. A fresh timestamp is fetched from TimeAPI.io and strictly validated (explicit offset, `Europe/Zurich`, offset consistent with Zurich DST rules), before any transaction is opened.
3. A short transaction locks the employee row (`UPDLOCK, ROWLOCK`), re-checks every invariant and writes.
4. The database backs this up with a filtered unique index (at most one open shift per employee), a composite tenant foreign key, check constraints and `rowversion`.

Tenant isolation: the company always comes from the signed-in user's database membership, never from the client. Requests for another company's data return 404.

## Prerequisites

- **Reviewer (Docker quick start):** Docker with Compose v2, and internet access (image downloads, `https://timeapi.io`). Nothing else.
  - **Host architecture:** x86-64 (amd64). The SQL Server 2022 image is published for amd64 only. On Apple Silicon (arm64) Docker Desktop can run it under Rosetta emulation, which Microsoft does not support and which was not verified here. Verified on Windows 11 with Docker Desktop (amd64 Linux containers, Compose v2.40).
  - **Resources:** SQL Server needs at least 2 GB of memory for the Docker VM (measured: about 1.2 GB for SQL Server and 125 MB for the app). Plan for about 3 GB of disk for images and volumes, and free loopback port 8080.
- **Development (hot reload) and tests:** additionally .NET SDK 10.0.300 or later (pinned by `global.json`, latest feature band allowed), Node.js 22+ and npm. Docker is used for the local SQL Server and the integration tests (Testcontainers).
- The automated tests never call `timeapi.io`; only real Clock In/Out does.

## Quick start (Docker, one command)

Requires only Docker (Compose v2) and internet access. No .NET SDK, Node.js, SQL Server tools, user-secrets or API key.

```bash
docker compose up --build
```

Open **http://localhost:8080** once the `app` service reports healthy (first run downloads about 2.5 GB of base images; the build itself takes well under a minute afterwards). Sign in with a [demo account](#demo-accounts-development-seed-only).

- **Local use only:** the app runs in the `Development` environment (automatic migrations, demo seed, cookies over plain HTTP) and is bound to `127.0.0.1:8080`. SQL Server is reachable only on the internal Compose network. This is **not a production deployment**; see [Production readiness](#production-readiness) for what production requires.
- **Credentials:** the SA password defaults to the clearly labelled local-only value `LocalDemoOnly_Passw0rd!`; override it with `MSSQL_SA_PASSWORD` in a git-ignored `.env` (see `.env.example`).
- **Data:** stored in the `attendance-sqldata` and `attendance-dpkeys` volumes and kept across restarts. `docker compose down` keeps the data; **`docker compose down -v` deletes it permanently**.
- Clock In/Out calls the real TimeAPI.io. If it is unreachable, nothing is recorded (503).

## Development (hot reload)

### 1. Start SQL Server

The dev override publishes the database on `127.0.0.1:14333` only.

```bash
cp .env.example .env          # optionally replace the placeholder password in .env
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --wait sqlserver
```

### 2. Configure the API connection string

The connection string is never committed. Store it in .NET user-secrets, which live outside the repository. Use the same password as in `.env`, and use `127.0.0.1` rather than `localhost` (the port is published on IPv4 loopback only, and `localhost` may resolve to IPv6 `::1`).

```bash
dotnet user-secrets set "ConnectionStrings:Attendance" "Server=127.0.0.1,14333;Database=Attendance;User Id=sa;Password=ChangeMe_LocalDev_123!;TrustServerCertificate=True;Encrypt=True" --project src/Attendance.Api
```

Alternatively, set the environment variable `ConnectionStrings__Attendance` to the same value.

### 3. Run the API

```bash
dotnet run --project src/Attendance.Api --launch-profile http
```

The API listens on `http://localhost:5080`. In Development it applies the EF Core migrations and seeds the demo data on startup. Check it with `curl http://localhost:5080/health/ready`.

### 4. Run the frontend

```bash
cd frontend
npm ci
npm run dev
```

Open **http://localhost:5173** and sign in with a demo account. Vite proxies `/api` to the API, so the browser sees a single origin and the cookies stay first-party.

## Demo accounts (Development seed only)

These credentials are intentionally public. They exist only when the API runs in the `Development` environment with `Seed:Enabled=true`, and only if the database contains no companies yet. Every demo account uses the password **`Demo-Passw0rd`** (set in `src/Attendance.Api/appsettings.Development.json`).

| Company | Administrator | Employees |
|---|---|---|
| Contoso Zurich AG | `admin@contoso.test` | `anna.meier@contoso.test`, `luca.weber@contoso.test` |
| Fabrikam Basel AG | `admin@fabrikam.test` | `sofia.brunner@fabrikam.test`, `noah.frei@fabrikam.test` |

## Using the application

**Employees** (and administrators, on their own *My attendance* page):

- See the current status and, when clocked in, the shift start time.
- Clock in and clock out. The button is disabled while the request runs, and the request is never retried automatically. After a conflict (for example, the shift was already closed in another tab) or an unknown outcome, the page re-reads the status from the server.
- Browse their history: clock in, clock out, duration and status, filtered by Zurich date and paginated. All times are shown in Europe/Zurich with the UTC offset; overnight shifts are marked "+1 day".

**Administrators** additionally:

- *Employees:* list the company's employees (name, email, role, active/clocked-in status), create regular employees (with field validation and duplicate-email feedback), and deactivate employees after an inline confirmation. Deactivation is refused while the employee is clocked in, and administrators cannot deactivate themselves.
- *Company attendance:* all shifts in the company, filtered by employee and Zurich date range, paginated.

If the time provider is unavailable, the UI says that nothing was recorded and asks the user to try again.

## Database configuration and migrations

- **Schema:** EF Core migrations in `src/Attendance.Infrastructure/Persistence/Migrations`.
- **Development:** `Database:MigrateOnStartup=true` and `Seed:Enabled=true` are set in `appsettings.Development.json`, so `dotnet run` creates and seeds the database.
- **Other environments:** both default to `false`. Apply migrations explicitly, preferably from a reviewed script:

```bash
dotnet tool install --global dotnet-ef        # once

# Idempotent SQL script for review and deployment
dotnet ef migrations script --idempotent -p src/Attendance.Infrastructure -s src/Attendance.Api -o migrate.sql

# Or apply directly to an explicitly named database (required: there is no default target)
dotnet ef database update -p src/Attendance.Infrastructure -s src/Attendance.Api --connection "<connection string>"

# Add a migration after a model change; remove the last unapplied one without a database check
dotnet ef migrations add <Name> -p src/Attendance.Infrastructure -s src/Attendance.Api
dotnet ef migrations remove --force -p src/Attendance.Infrastructure -s src/Attendance.Api
dotnet ef migrations has-pending-model-changes -p src/Attendance.Infrastructure -s src/Attendance.Api
```

The EF CLI's design-time factory deliberately has **no connection string** (D10). `migrations add/script/has-pending-model-changes` never connect. `database update`, `database drop` and `migrations remove` (without `--force`) fail with an explanatory error unless `--connection` names the target, so the CLI can never silently reach another local SQL Server. In Development, simply starting the API applies the migrations.

**Reset the local database (destructive):** `docker compose down -v` permanently deletes the SQL Server and Data Protection volumes of that Compose project, including all attendance data. The next start recreates and reseeds the database. Without `-v`, `docker compose down` keeps all data.

## Configuration reference

| Key | Default | Purpose |
|---|---|---|
| `ConnectionStrings:Attendance` | — (required) | SQL Server connection string. user-secrets or environment variable only |
| `Database:MigrateOnStartup` | `false` (`true` in Development) | Apply migrations at startup |
| `Seed:Enabled`, `Seed:DemoPassword` | `false` (enabled in Development) | Demo data; seeding runs only in Development |
| `TimeProvider:BaseUrl` | `https://timeapi.io` | Must be HTTPS |
| `TimeProvider:AttemptTimeout` / `TotalTimeout` | `00:00:02` / `00:00:05` | Per attempt up to the response headers; total for all attempts, body read, parsing and validation (a stalled body is bounded only by the total) |
| `TimeProvider:MaxRetries` / `RetryDelay` | `1` / `00:00:00.200` | Retries network errors, attempt timeouts, 5xx, 408 and 429; never other 4xx, body failures, invalid or cached (`Age`) responses, or the total timeout |
| `TimeProvider:SkewWarningThreshold` | `00:02:00` | Logs a warning only; never rejects or alters a timestamp |
| `RateLimiting:LoginPermitsPerMinute` | `10` | Per client IP |
| `Security:AllowInsecureDevelopmentCookies` | `false` (`true` in Development) | Allows the cookies over plain HTTP locally. The API refuses to start if this is set outside Development |

Environment variables use `__` as the separator, for example `TimeProvider__TotalTimeout=00:00:05`.

## API overview

All mutations require the auth cookie and the `X-XSRF-TOKEN` header (token from `GET /api/auth/antiforgery`, re-fetched after login and logout). Errors are ProblemDetails (`application/problem+json`) with a stable `code` extension and a `traceId`. In Development, the OpenAPI document is at `/openapi/v1.json`.

| Endpoint | Who | Notes |
|---|---|---|
| `GET /api/auth/antiforgery` | anyone | Returns `{ requestToken }` |
| `POST /api/auth/login`, `POST /api/auth/logout`, `GET /api/auth/me` | — / signed in | Login is rate limited; lockout after 5 failures for 15 min |
| `GET /api/attendance/me/current` | employee | `ClockedIn` / `ClockedOut` with the open shift |
| `POST /api/attendance/me/clock-in` | employee | No body; `Idempotency-Key` required. 201; 409 `attendance.already_clocked_in`; 503 `time.*` (nothing persisted) |
| `POST /api/attendance/me/shifts/{id}/clock-out` | employee | No body; `Idempotency-Key` required. 200; 404 for a shift that isn't yours; 409 `attendance.shift_already_closed`; 503 `time.*` |
| `GET /api/attendance/me/requests/{key}` | employee | Read-only: 200 `{ operation, shift }` for your committed request, else 404 `attendance.request_not_found` (it may still be in flight) |
| `GET /api/attendance/me/shifts?from&to&page&pageSize` | employee | `from`/`to` are Zurich dates (`yyyy-MM-dd`) applied to the clock-in instant |
| `GET /api/attendance/shifts?employeeId&from&to&page&pageSize` | admin | Company-wide history |
| `GET /api/employees?includeInactive&page&pageSize`, `GET /api/employees/{id}` | admin | Own company only; other companies return 404 |
| `POST /api/employees` | admin | `{firstName, lastName, email, initialPassword}`; always creates a regular employee |
| `POST /api/employees/{id}/deactivate` | admin | Soft deactivation; 409 while a shift is open or when targeting yourself |
| `GET /health/live`, `GET /health/ready` | anyone | Liveness; readiness includes the database |

**Idempotency (D1).** Clock In and Clock Out require exactly one `Idempotency-Key` header holding a canonical UUID (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`, not all zeros); otherwise 400 `request.idempotency_key_invalid`. Use a new key per user action. Resending a key that already committed returns the original status with `Idempotent-Replayed: true` and the shift's current state, without writing anything or calling the time provider. Reusing a key for another operation or shift returns 422 `attendance.idempotency_key_reused`. Only successes are recorded, so a key whose request failed can be retried.

Shift times are returned as UTC (`...Z`) and as Europe/Zurich with the offset (`...+01:00` / `+02:00`). Durations are computed by the server from the UTC instants.

## Tests and CI

```bash
# Backend: unit + integration tests. Testcontainers starts its own SQL Server (Docker required; no .env needed).
dotnet test Attendance.slnx

# Optional: explicit smoke test against the real TimeAPI.io (never part of the default run)
dotnet test tests/Attendance.UnitTests --filter "Category=LiveProvider" -- xUnit.Explicit=only

# Frontend
cd frontend && npm ci && npm run lint && npm run build

# Explicit browser smoke suite (Playwright; real Kestrel over HTTPS, SQL Server and the fake time source).
# Needs the built SPA (npm run build). The first run downloads Chromium.
dotnet test tests/Attendance.IntegrationTests --filter "Category=E2E" -- xUnit.Explicit=only

# Explicit bounded load verification (in process, simulated provider latency; see docs/PERFORMANCE.md)
dotnet test tests/Attendance.IntegrationTests --filter "Category=Load" -- xUnit.Explicit=only
```

The default run never calls the real provider: integration tests replace it with a deterministic fake that lives only in the test project. The integration tests cover concurrency (10 parallel Clock Ins and Clock Outs), tenant isolation, provider failure, duplicate requests and raw-SQL constraint checks. See the traceability table in [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md).

The browser suite (D15) covers six scenarios: the employee flow; a committed Clock In whose response is lost, reconciled after a reload without a duplicate, plus the explicit same-key retry; sign-out failures checked against the browser's real cookie state; administration with immediate deactivation; tenant isolation; and provider failure. The load test and its measured results are described in [docs/PERFORMANCE.md](docs/PERFORMANCE.md).

GitHub Actions (`.github/workflows/ci.yml`) runs the backend build and tests, the frontend lint and build, the Playwright browser suite, and a Docker Compose container smoke test (`scripts/container-smoke.sh`: readiness, SPA with CSP and cache headers, 404 problem for unknown API routes, demo login, non-root process, unpublished SQL port; no Clock In/Out, so no live provider dependency) on every push to `main` and on pull requests.

Run the smoke test locally against a separately named project: `docker compose -p smoke up -d --build --wait && bash scripts/container-smoke.sh smoke`, then `docker compose -p smoke down -v` (deletes only that project’s volumes).

## Production readiness

**Implemented safeguards**

- Attendance timestamps only from the external provider: strict validation, bounded timeouts and retry, no fallback; 503 and nothing persisted on failure.
- Concurrency safety: employee-row locking, invariants re-checked inside the transaction, and database constraints as the final backstop.
- Durable request idempotency for Clock In and Clock Out: at most one attendance event per key, enforced by a ledger table with composite ownership keys (D1).
- Tenant isolation from the server-side membership; cross-tenant access returns 404; tested at the API and database level.
- Identity password hashing, lockout, a login rate limit, and an HttpOnly, Secure, SameSite=Strict cookie with an 8 h non-sliding lifetime.
- Antiforgery on every mutation, including login and logout.
- Deactivated employees are rejected on their very next request (membership is checked on every request) and their security stamp is rotated.
- No secrets in the repository; the API refuses to start with the development cookie relaxation outside Development.
- ProblemDetails with stable codes and no internal details. `Cache-Control: no-store` on API responses, plus `nosniff`, `X-Frame-Options: DENY` and `Referrer-Policy: no-referrer`.
- Structured JSON logs outside Development, without personal data; provider latency and failures are logged.
- Low-cardinality metrics (D15): `attendance.mutations` by operation, outcome (recorded, replayed, rejected, provider failure, cancelled) and error code, and `attendance.time_provider.duration` by outcome. Inspect them locally with `dotnet-counters monitor -n Attendance.Api --counters Attendance,Attendance.TimeProvider`.
- Liveness and readiness health checks; migrations applied explicitly outside Development.
- Compiled SPA served same-origin by the API with a strict Content-Security-Policy (no inline scripts or styles), immutable caching for hashed assets and no SPA fallback; non-root container image without secrets (D17).
- CI for the backend tests (with real SQL Server), the frontend build, the browser smoke suite and the container stack; a bounded load verification (`docs/PERFORMANCE.md`).

**Required before production (not implemented)**

- **Time provider:** a contracted provider with an SLA behind the same `IExternalTimeSource` port. TimeAPI.io publishes no SLA, rate limits or freshness guarantee.
- **Hosting:** the Docker stack is local-only (Development environment, plain HTTP, `sa`). Production needs TLS termination, the `Production` environment, and `ForwardedHeaders` configuration so rate limiting and HTTPS see the real client.
- **Data Protection keys** protected at rest (the local volume stores them unencrypted) and shared across instances (otherwise cookies and antiforgery tokens break on restart or scale-out).
- **Secrets** in a vault (for example Azure Key Vault); a least-privilege SQL login instead of `sa`.
- **Observability:** an OpenTelemetry exporter for the existing meters (`Attendance`, `Attendance.TimeProvider`) plus dashboards and alerts (for example provider failure ratio above 5 % over 5 minutes, provider p95 above 2 s, lock-wait and 5xx rates); centralised logs and tracing.
- **Operations:** backups and restore tests, an audited attendance-correction workflow (an open shift currently blocks deactivation), password reset and an account-recovery flow, and company onboarding.
- **Robustness:** per-user mutation rate limits, and data retention and GDPR/nDSG processes.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `http://localhost:8080` does not load right after `docker compose up --build` | Wait until `docker compose ps` shows `app` as `healthy` (migrations and seed run on first start); check `docker compose logs app` |
| `Bind for 127.0.0.1:8080 failed: port is already allocated` | Another process uses port 8080; stop it (the reviewer port is fixed) |
| `dotnet run` cannot reach SQL Server after using the Docker quick start | The reviewer stack does not publish SQL Server; start it with the dev override: `docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --wait sqlserver` |
| `dotnet ef database update` fails with "no database connection by design" | Intended (D10): pass `--connection "<target>"`, or let the API migrate in Development |
| `Connection string 'Attendance' is not configured` at API start | Complete [step 2](#2-configure-the-api-connection-string) |
| API start times out connecting to SQL Server (error 258) | Use `127.0.0.1` in the connection string, not `localhost`; check `docker compose ps` shows `healthy` |
| Login fails for `sa` after changing the password in `.env` | The existing volume keeps the password it was created with; restore the old value, or reset with `docker compose down -v` (**permanently deletes local data**) |
| Demo accounts do not exist | The seed runs only in Development and only on an empty database; reset with `docker compose down -v` (**permanently deletes local data**) |
| Clock In shows "The external Zurich time service is temporarily unavailable" | TimeAPI.io is unreachable or returned an invalid response. Nothing was recorded; retry. Check outbound HTTPS access to `timeapi.io` |
| `Port 5173 is already in use` / `address already in use :5080` | Stop the other process; the ports are fixed (`strictPort`) |
| Tests fail with Docker or Testcontainers errors | Start Docker Desktop; the first run pulls the SQL Server image (about 1.5 GB) |
| Build fails because files are locked by `Attendance.Api.exe` | Stop the running API before building or testing |
| "Your security token expired. Please try the action again." | The antiforgery key changed (for example, after an API restart with new keys); the page fetched a new token, so retry |
