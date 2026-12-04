# Attendance Management System: Implementation Plan

> **Document structure.** **Revision 2** (directly below) is the plan proposed for approval. Where the two conflict, Revision 2 wins. **Revision 1** (further down) is kept unchanged as the original proposal and as the detailed reference for schema, API contracts and the test catalogue. In M0 both are committed under `.claude/plans/`.

---

# Revision 2 (2026-12-04, after the human architectural review)

## R2.1 Decisions (all confirmed by the human)

| ID | Decision |
|---|---|
| D1 | Duplicate requests are rejected based on current shift state (P0). Full `Idempotency-Key` support is P1 and deferred unless time allows |
| D2 | Deactivation returns 409 while the employee has an open shift. Soft deactivation only. Shifts are never auto-closed |
| D3 | ASP.NET Core Identity with an HttpOnly, Secure, SameSite=Strict cookie. Built-in antiforgery on every mutation, including login and logout |
| D4 | Strict validation of the provider response. Server clock skew is only logged as a warning |
| D5 | TimeAPI.io v1 `/api/v1/time/current/zone?timezone=Europe/Zurich`, with no fallback provider |
| D6 | Pragmatic Clean Architecture (4 projects plus 2 test projects). Endpoints call application services directly. Minimal APIs. No MediatR and no generic repositories |
| **D7 (modified)** | Admins can create **regular employees only**. The creation request has **no role field**. Admins cannot deactivate themselves. CompanyAdmin accounts come only from the seed or provisioning step |
| D8 | IDs are UUID v7. A **unique database index on Identity's `NormalizedEmail`** enforces one account per email (`RequireUniqueEmail=true`) |
| D9 | Every query passes `companyId` explicitly. Composite foreign keys make a cross-tenant shift impossible in the database |
| D10 | Migrations apply on startup only when `Database:MigrateOnStartup=true` (dev and compose). The demo seed runs only in Development. Production uses an idempotent migration script |

## R2.2 Architectural refinements (these replace the matching parts of Revision 1)

**Persistence and transactions**
- **Atomic employee provisioning.** `AppDbContext : IdentityDbContext`, so `UserManager` shares the scoped DbContext. One transaction (`BeginTransactionAsync`) wraps `UserManager.CreateAsync`, adding the `Employee`, `SaveChanges` and `Commit`. If either insert fails, both roll back. A unique-email race shows up as a unique-index violation, which maps to 409 `employee.email_taken`.
- **One locking order everywhere: employee first.** Clock In, Clock Out and Deactivate each open a short READ COMMITTED transaction. Each transaction:
  1. Starts with `SELECT … FROM Employees WITH (UPDLOCK, ROWLOCK) WHERE Id=@e AND CompanyId=@c`.
  2. Re-reads the shift(s).
  3. Re-checks every invariant: employee active, open shift exists or not, chronology.
  4. Writes, then commits.

  The consistent lock order serializes every attendance mutation per employee and **reduces deadlock risk, but does not guarantee deadlocks can't happen**. Lock escalation, index-key locks and query plans can still produce one. If SQL Server picks the request as a deadlock victim (error 1205), the request maps to 409 `attendance.concurrent_modification` and the client re-reads its state. The transaction is not retried automatically with the timestamp it already fetched. The database checks stay in place as a backstop:
  - filtered unique index (one open shift per employee)
  - conditional `WHERE ClockOutUtc IS NULL` on Clock Out
  - CHECK constraints
- **The external time is fetched before the transaction opens.** No transaction or lock is held during the HTTP call.
  - Before the call: a cheap read-only pre-check avoids pointless provider calls.
  - Inside the transaction: everything is checked again.
  - If a check fails inside the transaction, the fetched timestamp is thrown away. It is never stored and never adjusted.
- **UTC preserved end to end.**
  - In code: `DateTimeOffset` with offset zero, or `DateTime` with `Kind=Utc`.
  - In the database: a `datetime2(7)` column.
  - On read: an EF value converter marks values as `DateTimeKind.Utc`, so they don't come back as `Unspecified`.
  - In JSON: always ISO-8601 with a `Z` suffix.
  - Integration test: the stored value equals the provider instant to the tick, and the JSON ends in `Z`.

**Authentication**
- **Cookie lifetime:** `ExpireTimeSpan = 8h`, `SlidingExpiration = false`.
- **Antiforgery token refresh:** login and logout both require a valid token.
  - Antiforgery tokens are bound to the user identity. The login or logout response still runs as the previous identity (`HttpContext.User` doesn't change mid-request).
  - So the SPA gets a fresh token with a **separate follow-up request**, `GET /api/auth/antiforgery`, right after a successful login or logout, before its next mutation.
- **Inactive employees cannot log in.** Login checks `Employee.IsActive` and returns the same generic 401 as a bad password. On every request, middleware loads the employee from the database; inactive or missing returns 401 and clears the cookie.
- **Security stamp validation is kept** (`ValidationInterval` = 5 min). The stamp is updated on deactivation and on any password change, so this is a second, independent revocation path.

**Time provider**
- **Bounded timeout covers the whole call.** Two layers:
  - A linked `CancellationTokenSource` with `TotalTimeout` (5 s) wraps the full operation: send, read the body, deserialize, validate.
  - Each attempt has its own timeout in the resilience pipeline, and responses are read with `ResponseContentRead`.

  `MaxResponseContentBufferSize` = 64 KB. A slow or never-ending body can't hang the request.
- **A retried response is not assumed to be newer.** Each attempt is validated on its own. The timestamp stored is the validated value from the attempt that succeeded. The chronology checks inside the transaction use the database rows, not the order of the HTTP attempts, so an out-of-order value is rejected with 503 `time.inconsistent`.
- **Caching check (2026-12-04 21:55):**
  - Successful responses carry no `Cache-Control`, `Age`, `ETag`, `Expires`, `Via` or `X-Cache` headers.
  - Consecutive calls return different microsecond values, so responses look freshly generated.
  - The provider publishes no freshness guarantee.
  - Two requests that **sent** `Cache-Control: no-cache` both got 502. Plain requests succeeded. Earlier, one plain request also got 502, so the link to that header is unconfirmed.
  - Decision: don't send cache-busting headers, keep rejecting any response carrying `Age`, and document the uncertainty.

**Display and filtering**
- **DST display.** The API returns Zurich-local ISO strings with their offset. History tables and the status card always show times with the offset (e.g. `25.10.2026 02:30 (UTC+02:00)` vs `(UTC+01:00)`), so the repeated hour at the fall-back transition is never ambiguous.
- **History filtering.** The `from`/`to` filters are Zurich calendar dates applied to the **clock-in instant**: `[from 00:00 Zurich, to+1 00:00 Zurich)`, converted to UTC with `TimeZoneInfo`. An overnight shift belongs to the day it started. Documented in the README and the API description.

## R2.3 Gaps from Revision 1 that are now closed

1. The D7 contradiction is resolved: there is no role field. Escalation tests: a role field in the create request is ignored or rejected; an employee calling `POST /employees` → 403; an admin creating a user in another company is impossible because `companyId` is never taken from input.
2. A **successful deactivation** test is added (200, history still readable, login now 401).
3. **Known limitation documented:** an abandoned open shift blocks deactivation until an audited correction workflow exists. Immediate security suspension (a locked account) is listed separately as future work.
4. Session policy fixed: 8 h, no sliding expiration.
5. DECISIONS.md entries must cover:
   - **Auth:** session lifetime, the two revocation paths (database check and security stamp), cookie flags, CSRF, why cookies rather than JWT, and Data Protection keys.
   - **Time:** the authoritative provider timestamp vs monotonic latency measurement (`Stopwatch`) vs the server clock used only for diagnostics.
6. Provider caching checked, as far as possible (above).
7. Security stamp is updated on deactivation and on password change.
8. `AI_COLLABORATION.md` gets a concise summary of the real review events: the provider probe results, the four refined decisions, the D7 modification, these refinements, and the budget cut.

## R2.4 Scope against an ~8 h budget

**P0 (kept)**
- Cookie auth with CSRF protection
- Tenant-scoped employee admin: list, create, deactivate
- Clock In and Clock Out (bound to a shift), current status, personal and company history (paginated, Zurich date filter)
- Time provider with validation and an overall timeout
- Database constraints and employee-first locking
- Unit tests
- Testcontainers integration tests for the critical scenarios
- Simple React UI: employee page and two admin pages
- Docker Compose with SQL Server and the API (the frontend runs through `npm run dev` with the Vite proxy)
- Health checks and JSON logs
- Login rate limiting and lockout
- README, DECISIONS, CLAUDE.md (short), REQUIREMENTS with traceability, AI_COLLABORATION

**Deferred, done only if time remains, in this order**
1. GitHub Actions CI (about 20 min, worth doing if possible)
2. Frontend container (nginx)
3. Per-user rate limit on attendance mutations
4. `Idempotency-Key`
5. Scalar UI (raw OpenAPI JSON stays available)
6. Employee detail page
7. Vitest

**Test catalogue trimmed to the critical set.** Unit tests:
- domain invariants
- overnight and DST durations
- Zurich formatting and date ranges
- provider validation (good, no offset, wrong zone, offset mismatch, malformed, 5xx/429, timeout, slow body, `Age` header, skew only logged)

Integration tests:
- happy path and sequential shifts
- duplicate clock-in and clock-out
- delayed clock-out retry on an old shift
- parallel clock-in ×10 and parallel clock-out ×10
- clock-in racing deactivation
- provider failure (no rows written)
- exact timestamp persistence and UTC round-trip
- constraints via raw SQL (second open shift, cross-tenant foreign key, clock-out before clock-in)
- auth: login, bad password, inactive login, logout, 401/403, missing CSRF, token refresh after login and logout, stale cookie after deactivation
- atomic employee provisioning:
  - a successful create inserts both the Identity user and the Employee
  - when the Employee insert fails, the transaction rolls back and no orphaned `AspNetUsers` row remains
  - a duplicate or concurrent create with the same email → exactly one success, the others 409
- cross-tenant reads and writes return 404
- an employee reading another employee's shifts
- successful deactivation and deactivation with an open shift

## R2.5 Milestones (4 approval checkpoints)

| M | Content | Exit criteria (checkpoint) | Est. |
|---|---|---|---|
| **M0 Plan & guidance** | Both plan revisions, `CLAUDE.md`, `docs/REQUIREMENTS.md` (requirements, assumptions, acceptance criteria), `DECISIONS.md` (D1–D10 at short-entry depth), `docs/AI_COLLABORATION.md`, `.gitignore`, `.editorconfig` | Files reviewed → commit → **push** | 0.5 h |
| **M1 Walking skeleton** | Solution scaffold (central package versions checked against .NET 10), domain and unit tests, `AppDbContext`, schema, initial migration, SQL Server in Docker, Identity cookie, antiforgery, current-employee middleware, dev seed (2 companies), Vite React app with login and a "me" page | **SQL Server reached locally. Real browser login works through the Vite proxy (cookie and CSRF confirmed in devtools). Cross-tenant `/me` checked.** Build and unit tests pass → 2–3 commits → **push** | 2.5 h |
| **M2 Attendance core** | Time provider client and validation, Clock In/Out/current/history, employee create/deactivate/list, company history, ProblemDetails error mapping, Testcontainers fixture and the integration catalogue | All tests pass against real SQL Server (exact output reported). Manual clock in/out against live TimeAPI.io → 2–3 commits → **push** | 3 h |
| **M3 UI, reproducibility, docs** | Finished employee and admin pages (loading, empty, error, 503 states, offset display), `docker-compose.yml` (SQL Server and API), full README (setup, migrations, demo accounts, tests, API examples, troubleshooting, production readiness), DECISIONS finished, requirement-to-test traceability, `/code-review` and `/security-review` with real fixes, CI if time allows | Clean checkout: commands from the README alone produce a working system. Final review → commits → **final push** | 2 h |

**Critical path:** M1 → M2 → M3. If time runs short, cut from the deferred list, then UI polish. P0 tests, tenant isolation and the timestamp rule are never cut.

**Planned commits** (Conventional Commits, each verified before proposing):
- `docs: add requirements, implementation plan and project guidance`
- `chore: scaffold .NET 10 solution`
- `feat: add domain model, SQL Server schema and cookie authentication`
- `feat(time): integrate TimeAPI.io Europe/Zurich provider`
- `feat(attendance): add concurrency-safe clock in/out and history`
- `test: add SQL Server integration tests for invariants, tenancy and races`
- `feat(frontend): add employee and administrator pages`
- `build: add Docker Compose` (and CI)
- `docs: finalize README, decisions and production readiness`
- `fix: …` (review findings)

**Pushes:** after M0, M1 and M2, plus the final push. Commits may be grouped differently to match the actual work.

## R2.6 Blockers and risks

- ~~Blocker: the Docker daemon is not running.~~ This was observed at 21:10 when planning began. **Resolved (re-checked 2026-12-04, before the M0 commit):**
  - Docker Desktop is running (engine 29.1.2, Linux).
  - Docker Compose v2.40.3 works.
  - `mcr.microsoft.com/mssql/server:2022-latest` is pulled.

  No remaining blockers.
- **TimeAPI.io is unreliable at times** (two 502s seen in roughly 15 calls). This is handled by one retry, a 503 message in the UI, and the fake provider in tests. The provider's SLA and terms are unverified and documented as a production risk.
- **OneDrive:** if file locking breaks builds or `npm install`, pause sync.

---

# Revision 1 (original proposal, kept for reference)

## Context

This is a senior backend assessment: a multi-tenant SaaS attendance system (ASP.NET Core + SQL Server + React). The first customer is in Zurich, and payroll will consume the attendance data later. The key rule: every Clock In and Clock Out timestamp must come from an external Europe/Zurich time API, and no local clock may ever substitute for it. Correctness, tenant isolation, DB-enforced invariants, tests, docs and an honest Git history are graded as heavily as features.

**Starting state (verified 2026-12-04 21:10 CET):**
- The repo is empty except `.claude/settings.json` (`plansDirectory: .claude/plans`, default plan mode), with one commit, `dee5447`.
- Remote: `origin = https://github.com/BarakBH/attendance-system.git`. Branch `main` is clean.
- Tools: .NET SDK 10.0.302 (and 9.0.304), dotnet-ef 10.0.10, Node 22.23.1, npm 10.9.8, Docker 29.1.2 (**the daemon is not running, so Docker Desktop must be started**), sqlcmd 17. No `gh` CLI; pushing over https with git is enough.
- The repo sits under OneDrive. `node_modules`, `bin` and `obj` must be gitignored, and OneDrive sync may slow builds. If that happens, the fix is to pause sync.

**Deadline:** Sun 2026-12-06 10:00. That leaves about 36 h of wall-clock time, roughly 18–20 h of productive work. The scope below is sized to that.

---

## 1. Requirements and acceptance criteria (summary; full traceability in `docs/REQUIREMENTS.md`)

| # | Requirement (mandatory) | Acceptance criterion |
|---|---|---|
| R1 | ASP.NET Core, SQL Server, React | .NET 10 API, SQL Server 2022, React+TS (Vite) |
| R2 | Multi-tenant, companies manage their own employees | An admin can list, create and deactivate only their own company's employees. Cross-tenant access returns 404 |
| R3 | Employees clock in and out | Clock In creates an open shift. Clock Out closes it. All invariants hold under concurrency |
| R4 | External Europe/Zurich time is the only timestamp source | Every new mutation calls the provider. If the provider fails, the call returns 503 and nothing is persisted. No local fallback exists |
| R5 | Payroll-suitable data | UTC instants plus the provider offset, source and raw value. Shifts are closed, never overwritten. History is kept |
| R6 | Repo deliverables | README, DECISIONS, CLAUDE.md, `.claude/`, plans, AI collaboration log, production-readiness section, real history |

## 2. Ambiguities and assumptions

| Ambiguity | Assumption |
|---|---|
| Can an email belong to two companies? | No. The login email is globally unique: one identity, one employee, one company |
| Are admins also employees? | Yes. Every user is an `Employee` with `Role ∈ {CompanyAdmin, Employee}`, and admins can clock in too |
| Company provisioning | Development seed only (2 demo companies). A production onboarding CLI is deferred (documented) |
| Zero-length shift | Allowed (`ClockOut >= ClockIn`) |
| Breaks, corrections, manual edits | Out of scope. Corrections are documented as a future audited workflow |
| Initial employee password | The admin sets it at creation, subject to Identity's password policy. Forced password change is P2 |
| Attendance "day" for filtering | A Europe/Zurich calendar date, converted to a UTC range on the server |

## 3. Scope (P0 / P1 / P2)

**P0 (must ship):**
- Identity cookie auth with CSRF protection
- Tenant-scoped employee admin: list, create, soft deactivate
- Clock In and Clock Out, the latter bound to a shift ID
- Current status endpoint
- Personal history and company history, paginated
- External time provider with validation and bounded resilience
- DB constraints: composite FK, filtered unique index, check constraints, rowversion
- Concurrency-safe flows
- Unit tests plus Testcontainers SQL Server integration tests for every critical scenario
- React UI: employee and admin pages
- Docker Compose
- GitHub Actions CI
- Docs: README, DECISIONS, CLAUDE.md, REQUIREMENTS, AI_COLLABORATION
- Health checks, structured logging, login rate limiting, options validation

**P1 (only if P0 is done):**
- `Idempotency-Key` for Clock In and Clock Out
- Per-user rate limit on attendance mutations
- Employee detail page
- A few Vitest tests for formatting
- Manual `workflow_dispatch` live-provider smoke job

**P2 (documented only):**
- Attendance correction workflow and audit trail
- Production onboarding CLI
- Forced password change and password reset
- Second time provider
- CSV export for payroll

---

## 4. Architecture and dependency boundaries

```
Attendance.Domain          (no dependencies)        entities, invariants, domain errors
Attendance.Application     -> Domain                use-case services, ports (interfaces), Result/Error
Attendance.Infrastructure  -> Application, Domain   EF Core + SQL Server, Identity stores, time-provider HttpClient
Attendance.Api             -> Application, Infra    Minimal API endpoints, auth, antiforgery, ProblemDetails, OpenAPI, DI
Attendance.UnitTests       -> Domain, Application, Infrastructure (provider parsing with a stub handler)
Attendance.IntegrationTests-> Api (WebApplicationFactory + Testcontainers.MsSql)
frontend/                  React + TS + Vite
```

**Application ports:**
- `IExternalTimeSource`: named this way to avoid clashing with `System.TimeProvider`.
- `IAttendanceStore`: atomic write operations, returning typed outcomes.
- `IAttendanceQueries` and `IEmployeeQueries`: read-side projections.
- `IEmployeeAdminStore`.
- `ICurrentEmployeeAccessor`.

**Where EF lives:**
- The Application layer does **not** reference EF Core.
- Domain entities are mapped with Fluent API in Infrastructure.
- Query handlers live in Infrastructure, project straight to Application DTOs and use `AsNoTracking`.

## 5. Alternatives and challenges to the proposed architecture

- **MediatR: rejected.** Since v13 it is commercially licensed for larger organisations. It adds indirection and pipeline magic, and with about 8 use cases it buys nothing. Instead, plain application services (`AttendanceCommands`, `AttendanceQueries`, `EmployeeAdminService`) are called directly from endpoints. That gives "lightweight CQRS" as a class split only.
- **Generic Repository/UoW over EF: rejected.** `DbContext` already is a unit of work. What I *do* add is one narrow, intention-revealing `IAttendanceStore`, because the critical operations need SQL Server specifics: `UPDLOCK`, conditional `ExecuteUpdate`, and unique-violation translation. Those belong in Infrastructure and must be integration-tested.
- **Controllers vs Minimal APIs:** Minimal APIs with route groups, typed results, the .NET 10 built-in validation and built-in OpenAPI. Less ceremony. Scalar UI is shown in Development only.
- **Separate Contracts project:** not needed. DTOs live in Application (use-case results) and Api (request models).
- **EF global query filters for tenancy: not used as the primary mechanism.** Every store and query method takes `companyId` explicitly. The composite FKs stop cross-tenant links, and the integration tests prove isolation. Filters hide behavior and complicate login and seeding. This is noted as a possible defense-in-depth addition.
- **Shift model vs append-only events:** a **shift model** (`WorkShift` with ClockIn and nullable ClockOut). Invariants such as "one open shift" map directly onto a filtered unique index, payroll consumes in/out pairs, and no projection or pairing logic is needed. The cost: no native event log. The mitigation: shifts are never overwritten, and a closed shift is immutable (only `ClockOut* IS NULL` rows are updatable, and the conditional update enforces it). Future corrections go to a separate audited table.
- **Rejected:** Redis, queues, microservices, Kubernetes, distributed locks (SQL Server row locks and constraints are enough), and Serilog (the built-in JSON console logging is enough).

## 6. Database schema (SQL Server, EF Core 10 code-first migrations)

**IDs:** `uniqueidentifier`, generated in the app with `Guid.CreateVersion7()`. Non-enumerable IDs add IDOR defense in depth. Rows are never deleted, and every FK is `ON DELETE NO ACTION`.

**Companies**
- `Id` PK
- `Name nvarchar(200)` unique
- `CreatedAtUtc`

**AspNetUsers / Identity tables**
- Standard Identity tables.
- `Email` is unique.
- Identity roles are **not** used for authorization.

**Employees**
- `Id` PK, `CompanyId` FK→Companies.
- `UserId nvarchar(450)` FK→AspNetUsers, **unique**.
- `FirstName`, `LastName`.
- `Role tinyint` with CHECK in (1, 2).
- `IsActive bit`.
- `CreatedAtUtc`, `CreatedByEmployeeId null`, `DeactivatedAtUtc null`, `DeactivatedByEmployeeId null`.
- `RowVersion rowversion`.
- **Alternate key `UQ(CompanyId, Id)`**, the target for the composite FK.
- CHECK `(IsActive=1 AND DeactivatedAtUtc IS NULL) OR (IsActive=0 AND DeactivatedAtUtc IS NOT NULL)`.
- Audit timestamps use the server clock. They are *not* attendance timestamps; this distinction is documented.

**WorkShifts**
- `Id` PK, `CompanyId`, `EmployeeId`.
- **Composite FK `(CompanyId, EmployeeId) → Employees(CompanyId, Id)`**, which makes cross-tenant shifts impossible.
- Clock-in columns: `ClockInUtc datetime2(7)`, `ClockInUtcOffsetSeconds int`, `ClockInSource nvarchar(64)`, `ClockInProviderValue nvarchar(64)` (the raw provider string, for traceability).
- Matching clock-out columns `ClockOutUtc / ClockOutUtcOffsetSeconds / ClockOutSource / ClockOutProviderValue`, all nullable.
- `TimeZoneId varchar(64)` (= `Europe/Zurich`).
- `RowVersion`.

**WorkShifts constraints and indexes**
- CHECK: the clock-out columns are all null or all non-null.
- CHECK `ClockOutUtc IS NULL OR ClockOutUtc >= ClockInUtc`.
- CHECK on offset range (±18 h).
- **Filtered unique index `UX_WorkShifts_Employee_Open ON (EmployeeId) WHERE ClockOutUtc IS NULL`**.
- `IX(CompanyId, ClockInUtc DESC, Id DESC)` for company history.
- `IX(EmployeeId, ClockInUtc DESC, Id DESC)` for personal history.

**Lifecycle**
- Employees are soft-deactivated only.
- Shifts go open → closed (terminal).
- Every constraint gets an integration test that bypasses the app using raw SQL inserts.

## 7. Authentication and multi-tenancy (approved: Identity + HttpOnly cookie)

**Identity and cookie**
- ASP.NET Core Identity (`AddIdentityCore` + SignInManager) for hashing (PBKDF2) and lockout (5 failures → 15 min).
- Cookie settings: `HttpOnly`, `Secure`, `SameSite=Strict`, 8 h absolute and sliding expiry.
- `Events.OnRedirectToLogin/AccessDenied` → 401/403 ProblemDetails instead of redirects.

**Same-origin setup**
- Vite proxy in dev and nginx in Compose, so there is no CORS policy at all.
- Development note: browsers treat `http://localhost` as a secure context, so `Secure` cookies work in Chrome, Edge and Firefox. This is documented, along with the option of an HTTPS dev certificate.

**CSRF**
- Built-in `IAntiforgery`.
- `GET /api/auth/antiforgery` sets the readable `XSRF-TOKEN` cookie.
- The SPA sends the `X-XSRF-TOKEN` header.
- An endpoint filter validates every POST/PUT/DELETE, **including login and logout**.
- The token is reissued after login and after logout.

**Tenant and identity resolution**
- Per request, a middleware loads `Employee {Id, CompanyId, Role, IsActive}` by `UserId` from the DB (one PK-indexed query) into a scoped `ICurrentEmployeeAccessor`.
- Missing or inactive → 401, and the cookie is cleared.
- Role comes from the DB, not from claims, so stale claims cannot escalate or outlive deactivation.
- Deactivation also calls `UpdateSecurityStampAsync`.
- The company ID is never read from client input.

**Authorization**
- Policies `CompanyAdmin` and `AnyEmployee`.
- Resource-level checks: every admin query filters `CompanyId = current.CompanyId`, and a miss returns **404**.
- Employee endpoints are `/me/...` only, so no employee-ID parameter exists to tamper with.

**Rate limiting and registration**
- Built-in rate limiter on `/api/auth/login`: fixed window, 10 per minute per IP.
- No public registration and no role-assignment endpoint. An admin can create users only with role `Employee`, plus `CompanyAdmin` if explicitly allowed (decision D7 below).

**Seeding and production keys**
- Demo seed runs only in `Development` and only when `Seed:Enabled=true`.
- It creates 2 companies, each with 1 admin and 2 employees.
- The demo password comes from config (documented in README, never in production config).
- Production requirement (documented): persistent, shared Data Protection keys.

## 8. External time provider

**Live evaluation (2026-12-04)**

| Candidate | Result |
|---|---|
| `timeapi.io /api/time/current/zone?timeZone=Europe/Zurich` (legacy) | 200, but `dateTime` is **local without offset** (`2026-12-04T21:10:21.947`). Ambiguous during the DST fall-back hour, so **rejected** |
| `timeapi.io /api/v1/time/current/zone?timezone=Europe/Zurich` | 200 with `date_time: "2026-12-04T21:10:22.464661+01:00"`, `timezone`, `utc_offset_seconds: 3600`, `dst_active`. HTTPS, no auth. Invalid zone → 400 text. **One transient 502 observed**, after which 5 out of 5 calls returned 200 in about 0.25 s. **Selected** |
| `timeapi.io /api/v1/time/current/utc` | 200 `{"utc_time":"...Z"}`. A possible secondary cross-check, not used (one call per operation) |
| `worldtimeapi.org` | Connection failed over both HTTPS and HTTP. **Rejected** (known reliability issues) |

Rate limits, SLA and commercial terms for timeapi.io are **not published or verified**. This is documented as a production risk, and the fix is a contracted provider behind the same port.

**Integration**
- Typed `HttpClient` `TimeApiIoTimeSource : IExternalTimeSource`.
- Options (`BaseUrl` must be https, `AttemptTimeout` = 2 s, `TotalTimeout` = 5 s, `MaxRetries` = 1, `SkewWarningThreshold` = 2 min) are validated with `ValidateOnStart`.
- `Microsoft.Extensions.Http.Resilience`: total timeout; one retry on 5xx, 408, 429 and timeouts, with jitter; attempt timeout. No circuit breaker (low volume).
- Request headers `Cache-Control: no-cache`. No app-level caching.
- No employee data in the request.
- `Stopwatch` measures latency (monotonic), which is logged.

**Validation** (any failure → `TimeProviderError`, mapped to 503 `time.provider_unavailable` or `time.provider_invalid_response`):
1. The status is 2xx and the JSON matches the schema.
2. `date_time` parses as `DateTimeOffset` with an **explicit offset**. A missing offset is rejected.
3. `timezone == "Europe/Zurich"`.
4. `utc_offset_seconds` equals the parsed offset.
5. The offset equals `TimeZoneInfo("Europe/Zurich").GetUtcOffset(instant)` (tz rules only, no clock read).
6. An `Age` response header beyond the threshold is rejected as explicit evidence of a stale or cached response.

**Result:** `ExternalTimestamp { UtcInstant, OffsetSeconds, TimeZoneId, Source="timeapi.io", RawValue }`.

**Diagnostics only:** if `|instant − serverUtcNow| > threshold`, a structured warning is logged. This never rejects a request and never alters the timestamp.

**Chronology checks** happen in the use case:
- The clock-out instant must be ≥ that shift's clock-in.
- The clock-in instant must be ≥ the employee's last clock-out.
- A violation → 503 `time.inconsistent` (an unreliable provider), and nothing is persisted or adjusted.

**Freshness:** the provider gives no signed or monotonic guarantee. Residual risks (provider clock accuracy, request latency of a few hundred ms, upstream caching) are documented. The timestamp is the instant the provider produced the response. A retry inside the resilience pipeline yields a newer and still authoritative value.

**Startup:** fail fast if `Europe/Zurich` cannot be resolved. This also checks that the container has tzdata.

**Tests only:** `FakeExternalTimeSource` lives only in the test projects, so production DI cannot register it.

## 9. Clock In and Clock Out flows (no transaction spans an HTTP call)

**Clock In:** `POST /api/attendance/me/clock-in`
1. Resolve the current employee from the DB. Inactive → 403 `employee.inactive`.
2. Pre-check, read-only: an open shift exists → 409 `attendance.already_clocked_in` (with the current shift). No provider call is made.
3. `await timeSource.GetCurrentAsync(ct)`. Failure → 503, nothing written.
4. A short transaction (READ COMMITTED):
   - `SELECT … FROM Employees WITH (UPDLOCK, ROWLOCK) WHERE Id=@e AND CompanyId=@c`.
   - Re-check `IsActive`.
   - Check `instant >= last ClockOutUtc`.
   - INSERT the shift.
   - COMMIT.
5. A unique-index violation (2601/2627) on `UX_WorkShifts_Employee_Open` → 409 `attendance.already_clocked_in`. The race loser's external timestamp is discarded and never persisted.
6. Return 201 + `ShiftDto`.

**Clock Out:** `POST /api/attendance/me/shifts/{shiftId}/clock-out` (bound to a shift ID, per the approved decision)
1. Resolve the employee. Inactive → 403.
2. Pre-check: the shift is not found for `(shiftId, employeeId, companyId)` → 404. It is already closed → 409 `attendance.shift_already_closed`. No provider call is made.
3. Fetch the external time. Failure → 503.
4. Domain check: `instant >= ClockInUtc`. Otherwise 503 `time.inconsistent`.
5. Atomic `ExecuteUpdateAsync`: `UPDATE WorkShifts SET ClockOut… WHERE Id=@s AND EmployeeId=@e AND CompanyId=@c AND ClockOutUtc IS NULL AND EXISTS(active employee)`.
6. 0 rows → re-read: closed → 409, otherwise 403 or 404. 1 row → 200 + `ShiftDto`.
7. A delayed retry of an old shift's clock-out cannot touch a newer shift (it targets a different ID), so it gets 409.

**Deactivate:** `POST /api/employees/{id}/deactivate` (admin)
1. Short transaction: `SELECT … WITH (UPDLOCK, ROWLOCK)` on the employee within the admin's company. Missing → 404.
2. Already inactive → 200, idempotent no-op.
3. An open shift exists → 409 `employee.has_open_shift`.
4. Otherwise set `IsActive=0` plus the audit columns, COMMIT, then update the security stamp.
5. An admin cannot deactivate themselves (409).

**Race: Clock In vs deactivation.** Both take `UPDLOCK` on the same Employees row, so they serialize:
- If clock-in commits first, deactivation then sees the open shift and returns 409.
- If deactivation commits first, clock-in re-checks `IsActive` and returns 403.

An inactive employee can never end up with an open shift.

## 10. Concurrency and idempotency (approved: state-based P0)

| Scenario | Protection | Outcome |
|---|---|---|
| Double-click or parallel Clock In | Pre-check + filtered unique index | One 201, the others 409 |
| Parallel Clock Out on the same shift | Conditional UPDATE `ClockOutUtc IS NULL` | One 200, the others 409; the first timestamp is kept |
| Clock In ∥ Clock Out | Clock Out targets a shift ID that already exists; Clock In fails the index while that shift is open | Consistent state |
| Lost response after commit | State-based: the retry gets 409 + current state | The client calls `GET /current` to reconcile |
| Delayed Clock In replay (after the user already clocked out) | **Not preventable without Idempotency-Key**: it would open a new shift | Documented limitation. P1 `Idempotency-Key` fixes it |
| Clock In ∥ deactivation | `UPDLOCK` on the employee row | See §9 |
| Out-of-order provider times | Chronology checks | 503, nothing persisted |
| Concurrent admin edits | `rowversion` on Employees and WorkShifts → `DbUpdateConcurrencyException` → 409 | |

The frontend disables buttons while a request is pending and **never auto-retries mutations**. The difference between state-based prevention and request idempotency is documented in DECISIONS.md.

## 11. REST API (all `/api`; ProblemDetails with `code` and `traceId` extensions)

| Method / path | Auth | Success | Errors |
|---|---|---|---|
| GET `/auth/antiforgery` | anon | 204 (sets token cookie) | |
| POST `/auth/login` `{email,password}` | anon + CSRF | 200 `MeDto` | 400, 401 (generic message), 429 |
| POST `/auth/logout` | auth + CSRF | 204 | 401 |
| GET `/auth/me` | auth | 200 `MeDto{employeeId,name,email,role,companyName}` | 401 |
| GET `/attendance/me/current` | employee | 200 `{status:"ClockedIn"\|"ClockedOut", openShift?:ShiftDto}` | 401, 403 |
| POST `/attendance/me/clock-in` (no body) | employee + CSRF | 201 `ShiftDto` | 403, 409, 503 |
| POST `/attendance/me/shifts/{shiftId}/clock-out` (no body) | employee + CSRF | 200 `ShiftDto` | 403, 404, 409, 503 |
| GET `/attendance/me/shifts?from&to&page&pageSize` | employee | 200 `Page<ShiftDto>` | 400 |
| GET `/employees?includeInactive&page&pageSize` | admin | 200 `Page<EmployeeDto>` | 403 |
| POST `/employees` `{firstName,lastName,email,initialPassword,role}` | admin + CSRF | 201 `EmployeeDto` + Location | 400, 409 (email taken) |
| GET `/employees/{id}` | admin | 200 | 404 (also for another tenant) |
| POST `/employees/{id}/deactivate` | admin + CSRF | 200 `EmployeeDto` | 404, 409 |
| GET `/attendance/shifts?employeeId&from&to&page&pageSize` | admin | 200 `Page<CompanyShiftDto>` | 400, 404 |

**ShiftDto:**
- `{id, clockInUtc, clockInZurich, clockOutUtc?, clockOutZurich?, durationSeconds?, timeSource}`.
- The Zurich values are ISO strings with the offset, computed through `TimeZoneInfo`.
- The duration is computed from UTC.

**Pagination and filters:**
- `pageSize` defaults to 20, max 100.
- Ordering is `ClockInUtc DESC, Id DESC`.
- `from`/`to` are Zurich `DateOnly` values converted to UTC bounds.

No mutation endpoint accepts a timestamp. OpenAPI is at `/openapi/v1.json`. API examples go in README and in an `.http` file.

**Status codes:**
- 400: validation
- 401: unauthenticated or inactive
- 403: wrong role, or inactive employee attempting attendance
- 404: not found or another tenant
- 409: state conflicts
- 503: time provider (with `Retry-After`)

## 12. Frontend (React + TS + Vite, react-router, fetch wrapper; no UI library)

- **API client:** fetches the antiforgery token, maps ProblemDetails to messages, has no mutation retries, and redirects on 401.
- **Pages:**
  - Login
  - **My attendance:** status card, Clock In / Clock Out buttons that disable while pending, confirmed server timestamps, and paged history
  - **Admin › Employees:** list, create form with validation errors, deactivate (shows the 409 open-shift message)
  - **Admin › Company attendance:** employee filter, date range, pagination
- **States:** loading, empty, a specific "time service unavailable, nothing was recorded" message, and unauthorized/forbidden.
- **Time display:** `Intl.DateTimeFormat('de-CH', {timeZone:'Europe/Zurich'})` on the server's UTC values. The browser never creates attendance times.

## 13. Testing strategy (written together with each milestone)

**UnitTests (xUnit)**
- **Domain:** `WorkShift.Close` rules, clock-out before clock-in, overnight duration, DST durations (2026-03-29 02:00→03:00, a 23 h day; 2026-10-25 a 25 h day, with the ambiguous 02:30 occurring twice), and Zurich conversion.
- **Provider parsing** with a stub `HttpMessageHandler`:
  - valid response
  - missing offset
  - wrong timezone
  - offset mismatch against tz rules
  - malformed JSON
  - 500, 502, 429
  - timeout, retry exhausted
  - stale `Age` header
  - skew → a warning is logged and the value is unchanged
- **Application services** with fakes: no store call when the provider fails, and the chronology checks.

**IntegrationTests**
- Setup: Testcontainers.MsSql (SQL Server 2022), a single container per collection, migrations applied, and a fresh company per test (no reset tool needed). `WebApplicationFactory` with the fake time source swapped in through `ConfigureTestServices`.
- **Constraints via raw SQL:** a second open shift fails, a cross-tenant shift FK fails, clock-out before clock-in fails, partial clock-out columns fail.
- **Attendance:** clock in/out happy path; sequential shifts; duplicate clock-in and clock-out; clock-out with no open shift; delayed clock-out retry on an old shift after a new shift is opened → 409 and the new shift is untouched; externally supplied timestamp stored exactly; overnight shift.
- **Concurrency:** 10 parallel clock-ins → exactly one 201 and one row, using a barrier in the fake source to force overlap; 10 parallel clock-outs → one 200; clock-in ∥ deactivate, repeated N times → never inactive with an open shift.
- **Provider failure:** timeout, outage or invalid response → 503 and zero rows changed.
- **Auth and tenancy:**
  - login OK, bad password, lockout
  - logout
  - unauthenticated → 401
  - an employee on admin endpoints → 403
  - admin A reading employee or shifts of B → 404
  - admin A deactivating B's employee → 404
  - an employee cannot see other employees' shifts
  - creating an admin when not allowed → 400 or 403
  - missing or invalid CSRF token → 400
  - an old cookie after deactivation → 401
- **Deactivation:** deactivating with an open shift → 409, history kept after deactivation, an inactive user's clock-in → 403/401.
- **Live smoke test:** a separate `[Trait("Category","LiveProvider")]` test, excluded by default with `--filter Category!=LiveProvider`.
- **Frontend:** `tsc --noEmit` + build in CI. Vitest is P1.
- No invented results: every report quotes the real `dotnet test` output.

## 14. Security and production readiness (implemented vs deferred)

**Implemented (P0):**
- HTTPS redirection and HSTS outside Development
- Secure cookies and CSRF protection
- Lockout and login rate limiting
- Tenant scoping and resource-level authorization
- ProblemDetails with no stack traces
- Options validation on start
- `/health/live` and `/health/ready` (DB check; the time provider is excluded from readiness to avoid flapping and is logged instead)
- JSON console logs with trace and correlation IDs (W3C `traceId` returned in ProblemDetails)
- Provider latency and failure logs
- Indexes for history queries
- Migrations: auto-apply only when `Database:MigrateOnStartup=true` (dev and compose); production uses an idempotent script (`dotnet ef migrations script --idempotent`)
- User secrets and env vars for secrets; nothing committed

**Deferred (documented):**
- Managed hosting, HA, backup and restore drills, DR
- Data Protection key persistence
- Provider SLA or contract and a secondary provider
- Monitoring and alerting
- Retention and the Swiss FADP privacy review
- Corrections and audit workflow
- Payroll export
- Load testing, pen testing
- Secret vault
- Account suspension separate from deactivation

## 15. Repository structure

```
/.github/workflows/ci.yml
/.claude/settings.json, /.claude/plans/*.md   (approved plans + revisions)
/src/Attendance.{Domain,Application,Infrastructure,Api}
/tests/Attendance.{UnitTests,IntegrationTests}
/frontend   (Vite React TS, nginx.conf, Dockerfile)
/docs/REQUIREMENTS.md, /docs/AI_COLLABORATION.md
/docker-compose.yml, /src/Attendance.Api/Dockerfile
/Attendance.slnx, /Directory.Build.props (nullable, warnings-as-errors, LangVersion), /Directory.Packages.props (central versions)
/.gitignore, /.editorconfig, /README.md, /DECISIONS.md, /CLAUDE.md
```

## 16. Documentation and Claude collaboration

**CLAUDE.md:** concise. Boundaries, the invariants list, the timestamp rule, commands, conventions, security rules, the git workflow (no commit or push without approval), the definition of done, and human review requirements.

**DECISIONS.md:** ADR-style entries:
- architecture and MediatR
- shift model
- tenancy
- cookie auth
- time provider
- concurrency and idempotency
- deactivation
- IDs
- migrations
- testing
- skew diagnostics

**AI_COLLABORATION.md:** started with real events:
1. The provider probe found that the legacy timeapi.io endpoint lacks an offset, saw a transient 502, and found worldtimeapi unreachable.
2. The human refined the 4 decisions: Clock Out bound to a shift ID; deactivation must be race-safe and stale-cookie-safe; antiforgery on login; skew is log-only.

Further events are appended at each milestone. Plans are kept in `.claude/plans/`.

## 17. Milestones (each ends with a review checkpoint, a proposed commit, and a stop)

| M | Objective | Key acceptance | Est. |
|---|---|---|---|
| M0 | Requirements and approved plan | This plan + REQUIREMENTS, DECISIONS skeleton, CLAUDE.md, AI_COLLABORATION, .gitignore, .editorconfig | 0.75 h |
| M1 | Solution scaffold | slnx, 6 projects, central packages (versions verified for .NET 10), Directory.Build.props, `dotnet build` passes, placeholder test runs | 1 h |
| M2 | Domain + unit tests | Entities, invariants, Zurich/DST helpers, tests green | 1.25 h |
| M3 | Persistence + migrations | DbContext, configs, initial migration, constraints + filtered index; Testcontainers fixture; constraint tests green | 2.5 h |
| M4 | Auth + tenancy + employee admin | Identity cookie, antiforgery, current-employee middleware, policies, admin endpoints, dev seed, auth/tenant tests | 3 h |
| M5 | External time provider | Typed client, validation, resilience, options, unit tests | 1.5 h |
| M6 | Attendance workflows + concurrency | Clock In/Out/current/history/company history, error mapping, all attendance + race + provider-failure integration tests | 3 h |
| M7 | Frontend | Pages in §12, wired to the API through the Vite proxy, manual walkthrough | 3 h |
| M8 | Docker + CI | Compose (sql, api, web/nginx), Dockerfiles, CI (backend tests with Testcontainers, frontend build), clean-checkout run | 1.5 h |
| M9 | Final docs + review | README complete, DECISIONS finalised, production readiness, traceability, `/code-review`, `/security-review`, real fixes | 2 h |

**Critical path:** M1 → M3 → M4 → M6 → M7 → M8 → M9. M2 and M5 depend only on M1 and the Application ports, so they can slot in flexibly.

**Schedule:**
- Tonight: M0, M1, M2
- Dec 5: M3 through M8
- Dec 6, 06:00–09:00: M9, final push by about 09:00
- Leave a 1 h buffer

## 18. Commit and push checkpoints

The commit sequence below uses Conventional Commits, one or more commits per milestone, each verified (git status, diff review, secret scan, build and tests) and approved before it is made.

1. `docs: add requirements, approved implementation plan and project guidance` (M0) → **push** (establishes the plan in history)
2. `chore: scaffold .NET 10 solution with central package management` (M1)
3. `feat(domain): add company, employee and work shift model with invariants` (M2)
4. `feat(persistence): add SQL Server schema, constraints and migrations` (M3) → **push**
5. `feat(auth): add cookie authentication, CSRF protection and tenant-scoped employee administration` (M4)
6. `feat(time): integrate external Europe/Zurich time provider with validation` (M5)
7. `feat(attendance): implement clock in/out with concurrency-safe persistence` (M6) → **push**
8. `feat(frontend): add employee and administrator interface` (M7)
9. `build: add Docker Compose and GitHub Actions CI` (M8) → **push** (CI runs for real)
10. `docs: finalize README, decisions and production readiness` + `fix: …` from the review (M9) → **final push**

## 19. Risks and prioritisation

| Risk | Mitigation |
|---|---|
| Docker daemon not running | **User starts Docker Desktop before M3**; Testcontainers and Compose need it |
| timeapi.io outage or rate limit (502 seen) | Retry once; 503 UX; CI uses the fake; the live smoke test is optional |
| Package incompatibility on .NET 10 | Verify versions in M1 before writing code |
| tzdata missing in the container | Fail-fast startup check; verified in M8 |
| Secure cookie over http in compose | localhost counts as a secure context; documented |
| Time overrun | Cut order: P1 items → admin employee detail → frontend polish. Never cut P0 tests or docs |
| OneDrive file locking | Pause sync if builds fail with file-in-use errors |

## 20. Decisions

**Approved by the human (2026-12-04):**
- **D1:** state-based duplicate prevention (P0), with `Idempotency-Key` as P1.
- **D2:** block deactivation while a shift is open (409), with UPDLOCK coordination.
- **D3:** Identity + HttpOnly SameSite=Strict cookie, with antiforgery on all mutations including login.
- **D4:** log-only skew warning with strict provider validation.

**Still need confirmation (recommended defaults shown):**
- **D5:** provider: timeapi.io `/api/v1/time/current/zone`, a single provider with no fallback.
- **D6:** architecture: 4 projects plus 2 test projects, no MediatR, no generic repositories, a narrow `IAttendanceStore`, Minimal APIs.
- **D7:** an admin may create employees with role `Employee` or `CompanyAdmin` within their own company. Self-deactivation is blocked.
- **D8:** IDs: `Guid.CreateVersion7()`. The login email is globally unique.
- **D9:** tenancy: explicit `companyId` scoping plus composite FKs (no EF global filters).
- **D10:** migrations auto-apply only in dev and compose. Provisioning is through the dev seed only.

## Verification (end to end)

1. `dotnet build -warnaserror` and `dotnet test --filter Category!=LiveProvider`. Unit and integration tests pass against real SQL Server 2022 through Testcontainers.
2. `cd frontend && npm ci && npm run build`.
3. `docker compose up --build`, then open http://localhost:8080:
   - Log in as the Company A employee, clock in, and confirm the shown time matches timeapi.io's Zurich time.
   - Clock out and check history.
   - Log in as the Company A admin: see only Company A employees, deactivating an employee with an open shift is refused with 409, and the company history works.
   - Log in as the Company B admin: no Company A data is visible.
4. Simulate an outage by setting the time BaseUrl to an invalid host. Clock In then shows the 503 message and no row is added (`sqlcmd` count).
5. `dotnet test --filter Category=LiveProvider` as an explicit live smoke test.
6. CI on GitHub is green after the M8 push.
