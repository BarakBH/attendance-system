# Attendance Management System

[![CI](https://github.com/BarakBH/attendance-system/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/BarakBH/attendance-system/actions/workflows/ci.yml)

A multi-tenant attendance system. Companies manage their employees, employees clock in and out, and administrators review company attendance and period totals. The first customer is in Zurich, and the data is intended to feed payroll later (payroll itself is out of scope).

Every Clock In and Clock Out timestamp comes from an external Europe/Zurich time API (TimeAPI.io). The browser, server and database clocks are never used as attendance timestamps, not even as a fallback: if the provider fails, nothing is recorded.

**Stack:** .NET 10 Minimal API, EF Core with SQL Server 2022, ASP.NET Core Identity (cookie), React 19 + TypeScript (Vite), xUnit v3 with Testcontainers and Playwright.

## Run it (Docker, one command)

```bash
docker compose up --build
```

Open **http://localhost:8080** once the `app` service is healthy and sign in with a [demo account](#demo-accounts). The first run downloads about 2.5 GB of base images; the build itself takes under a minute.

The stack is **for local review only**: it runs in the `Development` environment (automatic migrations, demo seed, cookies over plain HTTP), the app is bound to `127.0.0.1:8080`, and SQL Server is reachable only inside the Compose network. Data survives `docker compose down`; **`docker compose down -v` deletes it permanently**. See [Production considerations](#production-considerations-and-known-limitations).

### Reviewer prerequisites

- Docker with Compose v2, and internet access (base images and `https://timeapi.io`). No .NET SDK, Node.js, SQL Server tools, secrets or API key.
- An x86-64 host. The SQL Server 2022 image is amd64-only; Apple Silicon would need Rosetta emulation, which Microsoft does not support and which was not tested. Verified on Windows 11 with Docker Desktop (Compose v2.40).
- About 2 GB of memory for the Docker VM (measured: about 1.2 GB for SQL Server, 125 MB for the app), about 3 GB of disk, and a free loopback port 8080.
- The SA password defaults to the labelled local-only value `LocalDemoOnly_Passw0rd!`. Override it with `MSSQL_SA_PASSWORD` in a git-ignored `.env` (see `.env.example`).

### Demo accounts

Seeded only in `Development` on an empty database. All use the public password **`Demo-Passw0rd`**.

| Company | Administrator | Employees |
|---|---|---|
| Contoso Zurich AG | `admin@contoso.test` | `anna.meier@contoso.test`, `luca.weber@contoso.test` |
| Fabrikam Basel AG | `admin@fabrikam.test` | `sofia.brunner@fabrikam.test`, `noah.frei@fabrikam.test` |

### Reviewer walkthrough (about five minutes)

1. Sign in as `anna.meier@contoso.test`, press **Clock in**, wait a minute, press **Clock out**. Both times come from TimeAPI.io and are shown in Zurich time with the UTC offset; the history shows the duration computed by the server.
2. Sign in as `luca.weber@contoso.test` in a private window and clock in, leaving the shift open.
3. Sign in as `admin@contoso.test`. Under **Employees**, create an employee (try an invalid email first), then try to deactivate Luca: it is refused while he is clocked in.
4. Under **Company attendance**, choose today as *From* and *To* and press **Apply**. The summary shows Anna's worked time and Luca's open shift, which is counted but not timed. The paginated history below is independent of it.
5. Sign in as `admin@fabrikam.test`: none of Contoso's employees or shifts are visible.

[docs/WALKTHROUGH.md](docs/WALKTHROUGH.md) is a longer hands-on walkthrough, including uncertain outcomes, provider failure and immediate deactivation.

### Screenshots

Captured from a fresh Compose stack with the demo seed, through real UI actions and real TimeAPI.io timestamps (1280 px wide).

| Sign in | Employee attendance and history |
|---|---|
| ![Sign-in page](docs/images/01-sign-in.png) | ![Employee attendance with an open shift and history](docs/images/02-employee-attendance.png) |
| **Employee management** | **Company attendance with period summary** |
| ![Employee list with create form and an inactive employee](docs/images/03-employee-management.png) | ![Company attendance summary and history](docs/images/04-company-attendance-summary.png) |

## Documentation

| Document | Contents |
|---|---|
| [DECISIONS.md](DECISIONS.md) | Decisions D1–D18 with alternatives and trade-offs, edge cases, known limitations |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | Requirements, assumptions and requirement-to-test traceability |
| [docs/PERFORMANCE.md](docs/PERFORMANCE.md) | Bounded load verification: workload, measured results, limits |
| [docs/WALKTHROUGH.md](docs/WALKTHROUGH.md) | Optional hands-on technical walkthrough (about 12 minutes) |
| [docs/DEMO.md](docs/DEMO.md) | Submission video script (about 2 minutes) |
| [docs/AI_COLLABORATION.md](docs/AI_COLLABORATION.md) | How AI assistance (Claude Code) and developer review were used, including corrections |
| [CLAUDE.md](CLAUDE.md) | Rules for AI coding agents in this repository |

## Architecture

```mermaid
flowchart LR
    subgraph Browser
        SPA["React SPA<br/>(hash navigation)"]
    end
    subgraph Api["Attendance.Api"]
        EP["Minimal API endpoints<br/>cookie auth, antiforgery,<br/>ProblemDetails, metrics"]
        Static["Static hosting<br/>(Docker image only)"]
    end
    subgraph App["Attendance.Application"]
        UC["Use cases<br/>AttendanceService,<br/>EmployeeAdminService"]
        Ports["Ports<br/>IAttendanceStore, IAttendanceQueries,<br/>IExternalTimeSource, ..."]
    end
    Domain["Attendance.Domain<br/>entities, invariants,<br/>Zurich time rules"]
    subgraph Infra["Attendance.Infrastructure"]
        EF["EF Core stores and queries,<br/>Identity"]
        TC["TimeAPI.io client<br/>(timeouts, one retry, validation)"]
    end
    SQL[("SQL Server 2022")]
    TimeAPI(["TimeAPI.io<br/>Europe/Zurich"])

    SPA -- "same origin /api<br/>cookie + X-XSRF-TOKEN" --> EP
    SPA -. "index.html, /assets" .-> Static
    EP --> UC
    UC --> Domain
    UC --> Ports
    EF -. implements .-> Ports
    TC -. implements .-> Ports
    EF --> SQL
    TC -- HTTPS --> TimeAPI
```

| Project | Responsibility |
|---|---|
| `src/Attendance.Domain` | Entities (`Company`, `Employee`, `WorkShift`), invariants, domain errors, Zurich time rules. No dependencies. |
| `src/Attendance.Application` | Use-case services and port interfaces. No EF Core and no HTTP; a banned-API analyzer rejects local clock access at compile time. |
| `src/Attendance.Infrastructure` | EF Core (SQL Server) stores, queries and migrations, Identity stores, the TimeAPI.io client. |
| `src/Attendance.Api` | Endpoints, authentication and authorization, antiforgery, ProblemDetails mapping, metrics, DI composition, static hosting. |
| `frontend/` | React + TypeScript. Runtime dependencies are only `react` and `react-dom` (D11). |
| `tests/Attendance.UnitTests` | Domain, application services (fake ports), time-provider client (stub HTTP handler). |
| `tests/Attendance.IntegrationTests` | Real SQL Server via Testcontainers and a deterministic fake time source; also the explicit E2E and load suites. |

Endpoints call application services directly; there is no mediator or generic repository (D6). The fake time source exists only in the test projects.

## Database relationships

```mermaid
erDiagram
    Companies ||--o{ Employees : "employs"
    AspNetUsers ||--|| Employees : "signs in as"
    Employees ||--o{ WorkShifts : "(CompanyId, EmployeeId)"
    WorkShifts ||--o{ AttendanceRequests : "(CompanyId, EmployeeId, ShiftId)"
    Employees |o--o{ Employees : "created / deactivated by (same company)"

    Companies {
        uniqueidentifier Id PK
        nvarchar Name UK
    }
    Employees {
        uniqueidentifier Id PK
        uniqueidentifier CompanyId "AK (CompanyId, Id)"
        nvarchar UserId FK "unique"
        nvarchar FirstName
        nvarchar LastName
        tinyint Role
        bit IsActive
        uniqueidentifier CreatedByEmployeeId "FK (CompanyId, CreatedByEmployeeId)"
        uniqueidentifier DeactivatedByEmployeeId "FK (CompanyId, DeactivatedByEmployeeId)"
        rowversion RowVersion
    }
    WorkShifts {
        uniqueidentifier Id PK
        uniqueidentifier CompanyId "FK (CompanyId, EmployeeId)"
        uniqueidentifier EmployeeId "unique WHERE ClockOutUtc IS NULL"
        datetime2 ClockInUtc
        int ClockInUtcOffsetSeconds
        nvarchar ClockInProviderValue
        datetime2 ClockOutUtc "NULL while open, >= ClockInUtc"
        int ClockOutUtcOffsetSeconds
        nvarchar ClockOutProviderValue
        rowversion RowVersion
    }
    AttendanceRequests {
        uniqueidentifier CompanyId PK
        uniqueidentifier EmployeeId PK
        uniqueidentifier RequestKey PK
        tinyint Operation "1 ClockIn, 2 ClockOut; unique per shift"
        uniqueidentifier ShiftId FK
    }
```

- **Tenant integrity is enforced by the database, not only by queries.** A shift references `(CompanyId, EmployeeId)` on `Employees`, so a shift cannot belong to an employee of another company. Audit references (`CreatedBy`, `DeactivatedBy`) use the same composite pattern (D14).
- **At most one open shift per employee:** a filtered unique index on `EmployeeId WHERE ClockOutUtc IS NULL`. Check constraints keep the clock-out columns all-null or all-set and `ClockOutUtc >= ClockInUtc`.
- **The idempotency ledger** (`AttendanceRequests`; shifts created before it existed have no rows) has one identity per `(CompanyId, EmployeeId, RequestKey)` and at most one request per attendance event `(CompanyId, EmployeeId, ShiftId, Operation)`. Its composite FK to `WorkShifts` proves that the shift belongs to the same employee and company (D1).
- Each timestamp is stored as UTC (`datetime2`) with its provider offset and the raw provider value. Nothing is hard-deleted; deactivation is soft.
- Every FK is `NO ACTION`; there is no cascade anywhere in the schema.

## Attendance transaction boundaries

Clock In and Clock Out follow the same shape. The provider is called **before** any transaction is opened, and no transaction is held across an HTTP call.

```mermaid
sequenceDiagram
    autonumber
    participant B as Browser
    participant A as API (AttendanceService)
    participant D as SQL Server
    participant T as TimeAPI.io

    B->>A: POST /api/attendance/me/clock-in<br/>Idempotency-Key: K
    A->>D: ledger lookup K (no lock)
    alt K already committed
        D-->>A: shift S
        A-->>B: 201 + Idempotent-Replayed: true (no write, no provider call)
    end
    A->>D: state pre-check (no lock)
    alt conflict, for example already clocked in
        A->>D: BEGIN, lock employee row, ledger lookup K, END
        A-->>B: replay if K committed meanwhile, else 409
    end
    A->>T: GET current Europe/Zurich time
    alt timeout, 5xx, invalid or cached response
        A->>D: final ledger lookup K
        A-->>B: replay if K committed meanwhile, else 503 (nothing persisted)
    end
    T-->>A: 2026-12-05T08:10:03.1234567+01:00
    A->>D: BEGIN (READ COMMITTED)
    A->>D: SELECT employee WITH (UPDLOCK, ROWLOCK)
    A->>D: ledger lookup K, re-check active, open shift, chronology
    A->>D: INSERT WorkShift + INSERT AttendanceRequest
    A->>D: COMMIT
    A-->>B: 201 Created
```

- **The employee row is locked first** in every attendance and deactivation transaction, so Clock In, Clock Out and deactivation for one employee are serialized and all invariants are re-checked under the lock. Unrelated employees do not block each other.
- **The database is the final backstop:** the filtered unique index, the composite FKs, the check constraints and `rowversion`. A unique violation or deadlock (1205) clears the change tracker, looks the key up again, and otherwise returns 409 `attendance.concurrent_modification`. The fetched timestamp is never reused for an automatic retry (D2).
- **Clock Out names its shift** (`POST /api/attendance/me/shifts/{id}/clock-out`). A delayed retry for an old shift cannot close a newer one, and a closed shift is never modified.

## Idempotency and failure recovery

- **Every Clock In and Clock Out requires an `Idempotency-Key`** (one canonical UUID). The ledger row is written in the same locked transaction as the shift, and only for committed successes. A rejected or failed request therefore never "uses up" its key (D1).
- **A replay** of a committed key returns the original status with `Idempotent-Replayed: true` and the shift's current state. It writes nothing and does not call the provider, even while the provider is down. Reusing a key for another operation or shift returns 422.
- **The guarantee is at most one attendance event per key.** It is not exactly-once delivery: concurrent first attempts may each call the provider, and only one commits.
- **Lost responses in the browser.** The SPA stores the pending operation (account, action, shift, key; no timestamps or credentials) in `sessionStorage` before sending. After an uncertain outcome (no response, 5xx without a code, unreadable body), it asks the read-only `GET /api/attendance/me/requests/{key}`. If the request is not confirmed, the user chooses *Retry (same request)*, *Check again* or *Discard*. Mutations are never retried automatically (D11).
- **Sign-out is confirmed with the server.** If the logout response is lost, the SPA asks `GET /api/auth/me` and shows a blocking panel while the session is still valid, instead of pretending to be signed out (D3).

## Tenant isolation and authentication

- The company is taken from the authenticated user's **database membership** on every request, never from client input. Every query and command carries that `CompanyId`. Another company's resources return **404**, exactly like non-existent ones (D9).
- ASP.NET Core Identity with an HttpOnly, Secure, SameSite=Strict cookie (8 h, non-sliding). Login has lockout and a per-IP rate limit. Every mutation, including login and logout, requires an antiforgery token. There is no CORS policy because the SPA is same-origin (D3).
- Inactive employees are rejected on their **next request**, because the membership is loaded per request; old cookies stop working immediately. Deactivation is refused while the employee has an open shift (D2).
- Administrators can only create regular employees; there is no role field in the API (D7).
- API responses carry `Cache-Control: no-store`, `nosniff`, `X-Frame-Options: DENY` and `Referrer-Policy: no-referrer`. The SPA is served with a strict Content-Security-Policy without inline scripts or styles (D12, D17).

## External timestamp sourcing

- `TimeApiIoTimeSource` calls TimeAPI.io v1 for `Europe/Zurich`. It accepts a response only with an explicit offset, the right time zone, a `utc_offset_seconds` that matches the timestamp, an offset consistent with Zurich DST rules, and no `Age` header (D4).
- Bounded latency: 2 s per attempt up to the response headers, one jittered retry for network errors, timeouts, 5xx, 408 and 429, and 5 s in total including the body read and validation. A failure maps to **503** with `Retry-After`, and nothing is persisted (D5).
- Chronology is checked inside the locked transaction: a Clock Out earlier than its Clock In, or a Clock In earlier than the previous Clock Out, returns 503 `time.inconsistent` and nothing is adjusted.
- The server clock is used only for diagnostics (skew warning) and audit columns. `BannedApiAnalyzers` rejects `DateTime.UtcNow`, `TimeProvider.System` and similar in Domain and Application at compile time.
- No employee data is sent to the provider. TimeAPI.io has no SLA and gives no verifiable freshness guarantee; see the limitations below.
- **Display:** the API returns each instant as UTC (`...Z`) and as Zurich time with its offset. The UI only re-arranges the components of the Zurich string (`05.12.2026 08:10:03 UTC+01:00`); the browser time zone is never used and marks overnight shifts "+1 day". Durations are computed from the UTC instants, so DST transitions are exact.

**Attendance summary (D16).** `GET /api/attendance/summary?from&to[&employeeId]` (administrators, at most 366 days) aggregates in SQL Server over every shift whose Zurich clock-in date falls in the range, independent of history pagination. Worked time is the exact UTC sum of closed shifts (`DATEDIFF_BIG` in microseconds), rounded down to seconds once. Open shifts are counted but not timed, and inactive employees with history are included. Overnight and DST shifts count in full on their clock-in date; splitting them would be a payroll policy, which is out of scope.

## Testing and performance verification

| Suite | Command | What it covers |
|---|---|---|
| Unit (74) | `dotnet test tests/Attendance.UnitTests` | Domain rules, application decision tables with fake ports, time-provider validation, timeouts, retries, metrics |
| Integration (110) | `dotnet test tests/Attendance.IntegrationTests` | Real SQL Server 2022 (Testcontainers): 10-way concurrent Clock In/Out, same-key races, lost responses, idempotency, raw-SQL constraint checks, tenant isolation, authentication, deactivation, summary semantics, metrics |
| E2E (7, explicit) | `dotnet test tests/Attendance.IntegrationTests --filter "Category=E2E" -- xUnit.Explicit=only` | Playwright against the real API on Kestrel over HTTPS serving the built SPA: employee flow, lost Clock In response, same-key retry, lost sign-out, administration and deactivation, tenant isolation, provider failure |
| Load (explicit) | `dotnet test tests/Attendance.IntegrationTests --filter "Category=Load" -- xUnit.Explicit=only` | 50 employees in 2 companies, with and without same-employee contention; SQL invariants checked afterwards |
| Live provider (explicit) | `dotnet test tests/Attendance.UnitTests --filter "Category=LiveProvider" -- xUnit.Explicit=only` | One real TimeAPI.io call through the production client |
| Frontend | `cd frontend && npm ci && npm run lint && npm run build` | oxlint and the TypeScript build |

`dotnet test Attendance.slnx` runs the unit and integration suites; it needs Docker and never calls the real provider. The E2E suite needs `frontend/dist` (`npm run build`), and its first run downloads Chromium. Requirement-to-test traceability is in [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md).

**Load results** ([docs/PERFORMANCE.md](docs/PERFORMANCE.md)). On one local machine, in process with a simulated 50 ms provider latency, three runs gave 500–567 independent mutations/s with and without contention, 0 unexpected errors, exactly one recorded event per contended burst, and all SQL invariants holding. These are measured local results, **not a production capacity claim**: they exclude Kestrel, the network and the real provider.

**CI** (`.github/workflows/ci.yml`, every push to `main` and every pull request) runs four jobs: backend build and tests, frontend lint and build, the Playwright suite, and a Docker Compose smoke test. The smoke test (`scripts/container-smoke.sh`) checks readiness, the SPA with CSP and cache headers, a 404 problem for unknown API routes, demo login, the non-root process and the unpublished SQL port. It performs no Clock In/Out, so CI never depends on the live provider.

## Observability

- **Metrics** (`System.Diagnostics.Metrics`, D15): `attendance.mutations` by `operation`, `outcome` (`recorded`, `replayed`, `rejected`, `provider_failure`, `cancelled`) and `error.type` (the stable ProblemDetails code). `attendance.time_provider.duration` (seconds) by `outcome`. Tags are bounded: never IDs, keys, emails or messages. Inspect them locally with `dotnet-counters monitor -n Attendance.Api --counters Attendance,Attendance.TimeProvider`.
- **Logs:** structured JSON outside Development, with IDs only and no names, emails or tokens. Provider latency, failures and clock skew are logged.
- **Health:** `/health/live` and `/health/ready` (readiness includes the database). The Compose stack uses readiness for its health check.
- **Errors:** ProblemDetails with a stable `code` and a `traceId`, without internal details.

## Production considerations and known limitations

The Docker stack is a reviewer convenience, not a deployment. Before production:

- **Time provider:** a contracted provider with an SLA behind the same `IExternalTimeSource` port.
- **Hosting:** TLS termination, the `Production` environment (no seed, explicit migrations from a reviewed idempotent script, Secure cookies; the API refuses the development cookie relaxation outside Development), and `ForwardedHeaders` behind a proxy so that rate limiting sees the real client.
- **Secrets and keys:** a secret store, a least-privilege SQL login instead of `sa`, and Data Protection keys that are protected at rest and shared across instances.
- **Operations:** an OpenTelemetry exporter for the existing meters with dashboards and alerts, centralised logs, backups with restore tests, password reset, and company onboarding.

Known limitations (details in [DECISIONS.md](DECISIONS.md#known-limitations)):

- No attendance correction workflow: a forgotten clock-out stays open and blocks deactivation (D2; design note D18).
- Idempotency records committed successes only; a much later duplicate of a rejected request runs as a new intent, still subject to every invariant (D1).
- Logout ends the session in this browser; a copied cookie stays valid until it expires. Deactivation revokes all copies immediately (D3).
- TimeAPI.io offers no SLA, published rate limits or verifiable freshness. A cached response without an `Age` header cannot be detected (D5).
- Login is rate limited per IP only, and a non-existent email answers faster than a wrong password.
- Offset pagination; the employee filter loads the full employee list.
- No frontend unit tests; browser behaviour is covered by the Playwright suite.

---

## Development setup (hot reload)

Requires .NET SDK 10.0.300 or later (pinned by `global.json`), Node.js 22+ and Docker.

```bash
# 1. SQL Server on 127.0.0.1:14333 (dev override; the reviewer stack does not publish it)
cp .env.example .env                       # optionally change the placeholder password
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --wait sqlserver

# 2. Connection string in user-secrets (never committed); use 127.0.0.1, not localhost
dotnet user-secrets set "ConnectionStrings:Attendance" "Server=127.0.0.1,14333;Database=Attendance;User Id=sa;Password=<password from .env>;TrustServerCertificate=True;Encrypt=True" --project src/Attendance.Api

# 3. API on http://localhost:5080 (applies migrations and seeds in Development)
dotnet run --project src/Attendance.Api --launch-profile http

# 4. Frontend on http://localhost:5173 (Vite proxies /api, so the browser sees one origin)
cd frontend && npm ci && npm run dev
```

The environment variable `ConnectionStrings__Attendance` works instead of user-secrets.

### Migrations

Migrations live in `src/Attendance.Infrastructure/Persistence/Migrations`. Development applies them on startup. Elsewhere, apply a reviewed script:

```bash
dotnet ef migrations script --idempotent -p src/Attendance.Infrastructure -s src/Attendance.Api -o migrate.sql
dotnet ef database update -p src/Attendance.Infrastructure -s src/Attendance.Api --connection "<explicit target>"
dotnet ef migrations add <Name> -p src/Attendance.Infrastructure -s src/Attendance.Api
```

The EF design-time factory has no connection string (D10). Commands that touch a database fail with an explanatory error unless `--connection` names the target, so the CLI cannot reach an unintended SQL Server.

### Configuration

| Key | Default | Purpose |
|---|---|---|
| `ConnectionStrings:Attendance` | required | user-secrets or environment variable only |
| `Database:MigrateOnStartup` | `false` (`true` in Development) | Apply migrations at startup |
| `Seed:Enabled`, `Seed:DemoPassword` | `false` (enabled in Development) | Demo data; runs only in Development on an empty database |
| `TimeProvider:BaseUrl` | `https://timeapi.io` | Must be HTTPS |
| `TimeProvider:AttemptTimeout` / `TotalTimeout` | `00:00:02` / `00:00:05` | Per attempt up to the headers / everything including body and validation |
| `TimeProvider:MaxRetries` / `RetryDelay` | `1` / `00:00:00.200` | Retries network errors, attempt timeouts, 5xx, 408, 429 |
| `TimeProvider:SkewWarningThreshold` | `00:02:00` | Logs a warning only; never alters a timestamp |
| `RateLimiting:LoginPermitsPerMinute` | `10` | Per client IP |
| `Security:AllowInsecureDevelopmentCookies` | `false` (`true` in Development) | Cookies over plain HTTP locally; refused outside Development |

Environment variables use `__` as the separator, for example `TimeProvider__TotalTimeout=00:00:05`.

### API overview

Mutations need the auth cookie and the `X-XSRF-TOKEN` header (from `GET /api/auth/antiforgery`, re-fetched after login and logout). Errors are `application/problem+json` with a `code`. In Development the OpenAPI document is at `/openapi/v1.json`.

| Endpoint | Who | Notes |
|---|---|---|
| `GET /api/auth/antiforgery` | anyone | `{ requestToken }` |
| `POST /api/auth/login`, `POST /api/auth/logout`, `GET /api/auth/me` | — / signed in | Rate limited; lockout after 5 failures for 15 min |
| `GET /api/attendance/me/current` | employee | `ClockedIn` / `ClockedOut` with the open shift |
| `POST /api/attendance/me/clock-in` | employee | No body, `Idempotency-Key` required. 201; 409 `attendance.already_clocked_in`; 422 key reused; 503 `time.*` |
| `POST /api/attendance/me/shifts/{id}/clock-out` | employee | No body, `Idempotency-Key` required. 200; 404 not yours; 409 `attendance.shift_already_closed`; 503 `time.*` |
| `GET /api/attendance/me/requests/{key}` | employee | Read-only: 200 `{ operation, shift }` or 404 (not committed, or still in flight) |
| `GET /api/attendance/me/shifts?from&to&page&pageSize` | employee | Zurich dates applied to the clock-in instant |
| `GET /api/attendance/shifts?employeeId&from&to&page&pageSize` | admin | Company-wide history |
| `GET /api/attendance/summary?from&to&employeeId` | admin | Per-employee totals, both dates required, at most 366 days (D16) |
| `GET /api/employees?includeInactive&page&pageSize`, `GET /api/employees/{id}` | admin | Own company only |
| `POST /api/employees` | admin | `{ firstName, lastName, email, initialPassword }`; always a regular employee |
| `POST /api/employees/{id}/deactivate` | admin | Soft; 409 while a shift is open or for yourself |
| `GET /health/live`, `GET /health/ready` | anyone | Liveness / readiness including the database |

### Troubleshooting

| Symptom | Fix |
|---|---|
| `http://localhost:8080` does not load right after `docker compose up --build` | Wait until `docker compose ps` shows `app` as `healthy`; check `docker compose logs app` |
| `port is already allocated` for 8080 | Another process uses port 8080; stop it |
| `dotnet run` cannot reach SQL Server after the Docker quick start | Start SQL with the dev override (step 1 above); the reviewer stack does not publish it |
| `dotnet ef database update` reports "no database connection by design" | Intended (D10): pass `--connection "<target>"` |
| API start times out connecting to SQL Server (error 258) | Use `127.0.0.1`, not `localhost`, in the connection string |
| `sa` login fails after changing the password in `.env` | The volume keeps its original password; restore it, or reset with `docker compose down -v` (**deletes local data**) |
| Demo accounts are missing | The seed runs only in Development on an empty database |
| "The external Zurich time service is temporarily unavailable" | TimeAPI.io is unreachable or returned an invalid response. Nothing was recorded; try again |
| "Your security token expired. Please try the action again." | The antiforgery key changed (for example after a restart); the page fetched a new token |
| Tests fail with Testcontainers errors | Start Docker; the first run pulls the SQL Server image (about 1.5 GB) |
| Build fails because `Attendance.Api.exe` is locked | Stop the running API first |
