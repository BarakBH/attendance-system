# Architectural Decisions

Short records of the significant decisions. Each entry is approved by the developer. Entries are updated when a decision is revised, and implementation and test references are added as the code lands. The full reasoning is in `.claude/plans/senior-backend-engineering-serene-snowglobe.md`.

---

## D1. Duplicate prevention: state invariants plus a durable idempotency ledger (revised in M4)

- **Context.** Double-clicks, retries, multiple devices and lost responses can all produce duplicate Clock In or Clock Out requests. M0–M3 shipped state-based prevention only; M4 adds request idempotency (D13).
- **Layer 1, state invariants (unchanged since M2).**
  - A filtered unique index allows only one open shift per employee.
  - Clock Out targets an explicit `shiftId`; a closed shift is never modified (`rowversion`).
  - The frontend never retries a mutation automatically.
- **Layer 2, request idempotency (M4).**
  - `Idempotency-Key` is **required** on both mutations: exactly one canonical UUID (`D` format, not all zeros), otherwise 400 `request.idempotency_key_invalid`.
  - Identity is `(CompanyId, EmployeeId, key)` from the authenticated membership. The same UUID used by another employee or tenant is independent.
  - Ledger table `AttendanceRequests`: PK `(CompanyId, EmployeeId, RequestKey)` (one identity per key across both operations); unique `(CompanyId, EmployeeId, ShiftId, Operation)` (one request per attendance event); check `Operation IN (1, 2)`; composite FK `(CompanyId, EmployeeId, ShiftId) → WorkShifts(CompanyId, EmployeeId, Id)` proving ownership, with tenant membership following transitively from the existing shift FK.
  - The ledger row is inserted in the same transaction as the shift write, under the employee lock. **Only committed successes are recorded**: rejections, provider failures and rolled-back writes persist nothing, so a key is never poisoned.
  - A replay of a committed key returns the original status (201 with `Location`, or 200) with `Idempotent-Replayed: true` and the **current** representation of the shift. It writes nothing and does not call the provider. Reusing a key for another operation or another shift returns 422 `attendance.idempotency_key_reused`.
  - `GET /api/attendance/me/requests/{key}` is a read-only lookup (200 `{ operation, shift }` or 404 `attendance.request_not_found`). A 404 proves only that no committed request is visible at that moment, not that none is in flight.
- **Race handling.** The lock-free pre-check never answers a conflict on its own: the key is first looked up under the employee lock, so a same-key request that committed in between is replayed instead of reported as 409. After a provider failure, a final lookup replays a same-key request that committed meanwhile. After a unique violation or deadlock, the change tracker is cleared and the key is looked up again.
- **Guarantee.** At most one attendance event per (company, employee, key). Not exactly-once delivery: concurrent *first* attempts may each call the provider, and only one commits.
- **Residual.** A request that was rejected (409/404/422/503) records nothing, so a much later duplicate of it executes as a new intent, still subject to every state invariant. The SPA reuses a key only for an explicit user retry of an unresolved operation, so this needs an infrastructure-level replay.
- **Frontend (D11).** The operation identity (`companyId`, `employeeId`, action, target shift, key) is written to `sessionStorage` before sending. A definite outcome clears it; an uncertain one (no response, 5xx without a code, unreadable 2xx body) triggers the read-only lookup. If the lookup does not confirm it, the user sees an explicit *Retry (same request)* / *Check again* / *Discard* choice. The normal action button always starts a new key.
- **References.** `AttendanceService`, `AttendanceStore`, `Persistence/Configurations/AttendanceRequestConfiguration.cs`, migration `AttendanceRequests`, `frontend/src/pendingOperation.ts`. Tests: `IntegrationTests/IdempotencyTests.cs`, `DatabaseConstraintTests.cs`, `UnitTests/Application/AttendanceServiceTests.cs`.

## D2. Deactivation is blocked while a shift is open

- **Context.** Deactivating an employee who is still clocked in would leave a shift that never closes.
- **Alternatives.**
  - (a) Block the deactivation.
  - (b) Allow it and leave the shift open.
  - (c) Allow it and close the shift automatically.
- **Decision.** (a): return 409 `employee.has_open_shift`.
  - Deactivation is soft, so history is kept.
  - No synthetic clock-out timestamp is ever generated.
  - Admins cannot deactivate themselves.
- **Concurrency.** Clock In, Clock Out and deactivation all lock the employee row first (`UPDLOCK, ROWLOCK`) and re-check inside the transaction. Whichever commits second sees the other's result.
  - The consistent lock order reduces deadlock risk but **does not guarantee that deadlocks can't happen**.
  - A deadlock victim (SQL error 1205) gets 409 `attendance.concurrent_modification`.
  - It is not retried automatically with the timestamp it already fetched.
- **Implementation notes (M2).**
  - `AttendanceStore` and `EmployeeDirectory.DeactivateAsync` open a READ COMMITTED transaction and lock the row with `SELECT … FROM Employees WITH (UPDLOCK, ROWLOCK) WHERE Id = @e AND CompanyId = @c`. They then re-check active state, open shift and chronology before writing.
  - A read-only pre-check runs before the provider call, so an obvious conflict (already clocked in, shift not found, shift closed) returns quickly without a provider call. The locked re-check remains the authoritative one.
  - Clock Out relies on the employee lock plus the shift's `rowversion` concurrency token. EF issues `UPDATE … WHERE Id = @id AND RowVersion = @orig`, so the update can't overwrite a concurrent change. This replaces the planned `WHERE ClockOutUtc IS NULL`; under the lock the effect is equivalent.
  - After a successful deactivation commits, the security stamp is updated. The per-request membership check already rejects the employee even if that step fails.
  - Tests:
    - `IntegrationTests/AttendanceTests`: 10 parallel Clock Ins and 10 parallel Clock Outs, all held at a barrier inside the provider call so every request reaches the locked transaction; Clock In racing deactivation.
    - `EmployeeAdministrationTests`: deactivation with an open shift.
- **Limitations.**
  - If an employee never clocks out, the open shift blocks deactivation until an audited correction workflow exists (future work).
  - Immediately suspending an account for security reasons is a separate future capability.

## D3. Authentication: ASP.NET Core Identity with an HttpOnly cookie

- **Context.** A first-party React SPA talks to an ASP.NET Core API.
- **Alternatives.** Cookie sessions, or JWT with refresh tokens.
- **Decision.** Identity (password hashing, lockout) with a cookie: HttpOnly, Secure, SameSite=Strict.
  - The cookie lives 8 h, with no sliding expiration.
  - The SPA and API share one origin (Vite proxy in development, reverse proxy when deployed), so there is no CORS policy.
  - Built-in antiforgery protects every mutation, including login and logout.
  - Antiforgery tokens are tied to the user's identity, which doesn't change partway through the login or logout request. So the SPA fetches a fresh token with a follow-up `GET /api/auth/antiforgery` after each successful login or logout.
  - Authentication failures return 401/403 ProblemDetails, never a redirect.
- **Revocation.**
  1. Every request loads the employee from the database. An inactive or missing employee gets 401, and the cookie is cleared.
  2. Security stamp validation (5 min interval) stays on. The stamp is updated on deactivation and on password change.

  Login also rejects inactive employees, with the same generic 401 as a bad password.
- **Implementation notes (M1).**
  - `GET /api/auth/antiforgery` returns the request token in the JSON body, and the SPA keeps it in memory. Both the antiforgery cookie and the auth cookie are HttpOnly; neither is readable from script. This replaces the readable `XSRF-TOKEN` cookie proposed in plan Revision 1, and it means script never needs cookie access.
  - A cookie for a missing or inactive employee is cleared, and the request continues as **anonymous**. Protected endpoints then return 401. A browser holding a stale cookie can still reach the login endpoint.
  - **Development-only cookie relaxation.**
    - The antiforgery system refuses `SecurePolicy=Always` over plain HTTP, and local development runs over HTTP through the Vite proxy.
    - `Security:AllowInsecureDevelopmentCookies=true` (set only in `appsettings.Development.json`) switches both cookies to `SameAsRequest`.
    - The API **refuses to start** if the flag is set in any other environment.
    - The integration tests run in the `Testing` environment over HTTPS, so they exercise the production policy (`Secure=Always`).
    - **Docker reviewer stack (M4B, D17):** the container also runs in `Development` over plain HTTP on `127.0.0.1:8080`, so the same relaxation applies. Verified in the container: both cookies are `HttpOnly; SameSite=Strict` but **not `Secure`**. That is acceptable only because the stack is loopback-bound and local; production requires HTTPS and a non-Development environment, where the API refuses the flag. Data Protection keys are persisted in the `attendance-dpkeys` volume (unencrypted at rest, as the startup warning states), so sign-ins survive container re-creation.
  - References: `src/Attendance.Api/Program.cs`, `Security/CurrentEmployeeMiddleware.cs`, `Security/AntiforgeryValidationFilter.cs`. Tests: `tests/Attendance.IntegrationTests/AuthenticationTests.cs`.
- **Addendum (M4): logout versus deactivation.**
  - Logout deletes the cookie in **this browser**. There is no server-side session store, so a copy of the cookie taken earlier stays valid until its 8-hour expiry. No centralized revocation of ordinary logouts is claimed.
  - Deactivation is **immediate** for every copy of the cookie, through the per-request membership check. The security stamp rotation is secondary.
  - The SPA treats a failed or unanswered logout as unconfirmed: it asks `GET /api/auth/me` and shows a blocking "Sign-out could not be confirmed" panel (with attendance data hidden) unless the server answers 401. Login succeeds even if the follow-up antiforgery refresh fails; the next mutation fetches a token lazily.
- **Why not JWT.** The browser would have to keep a token readable by JavaScript, revocation would need refresh tokens or a denylist, and the extra code buys nothing here.
- **Production requirement.** Data Protection keys must be persistent and shared across all instances.

## D4. Time provider validation; server clock used only for diagnostics

- **Decision.** The provider's timestamp is the only attendance timestamp. A response is accepted only if:
  - the status is 2xx and the payload has the expected shape
  - the timestamp has an explicit offset
  - the timezone is `Europe/Zurich`
  - `utc_offset_seconds` matches the offset in the timestamp
  - the offset matches the Zurich DST rules for that instant
  - there is no `Age` header (a sign of a cached response)

  The server clock is compared only to log a skew warning (threshold 2 min). It never rejects a request and never changes the timestamp.
- **Three different notions of time.**
  - The **authoritative attendance timestamp** comes from the provider.
  - **Request latency** is measured with a monotonic `Stopwatch`.
  - The **server wall clock** is used for diagnostics and for audit columns such as `CreatedAtUtc`, never for attendance.
- **Chronology.**
  - Clock Out must not be earlier than the shift's Clock In.
  - Clock In must not be earlier than the employee's last Clock Out.
  - A violation returns 503 `time.inconsistent`, and nothing is persisted or adjusted.
  - A retried provider response is not assumed to be newer than the first attempt.
- **Implementation notes (M2).**
  - `TimeApiIoTimeSource` (Infrastructure) implements the `IExternalTimeSource` port (Application). Unit tests run it through its real DI registration, with a stub HTTP handler.
  - The format check requires `yyyy-MM-ddTHH:mm:ss[.fffffff]` followed by `Z` or `±hh:mm`. Values without an offset, and non-ISO values, are rejected before parsing.
  - The skew warning uses the injected `TimeProvider` for diagnostics only. A unit test proves that a 20-minute skew is logged and the provider value is kept unchanged.
  - References: `src/Attendance.Infrastructure/Time/`. Tests: `tests/Attendance.UnitTests/Time/TimeApiIoTimeSourceTests.cs`.

## D5. Provider: TimeAPI.io v1, no fallback

- **Evaluation (2026-12-04).**
  - The TimeAPI.io legacy endpoint returns local time with no offset, which is ambiguous, so it was rejected.
  - TimeAPI.io v1 `/api/v1/time/current/zone?timezone=Europe/Zurich` returns an ISO timestamp with offset, `utc_offset_seconds` and `timezone`, over HTTPS with no authentication. It was selected.
  - worldtimeapi.org could not be reached, so it was rejected.
  - Transient 502s were observed on TimeAPI.io.
  - Successful responses carry no caching headers, and microsecond values change from call to call.
- **Resilience (wording corrected in M4).**
  - One overall timeout (5 s) covers all attempts, reading the body, parsing and validating.
  - The per-attempt timeout (2 s) bounds each attempt **up to the response headers**. The body is buffered after the resilience pipeline, so a slow or stalled body is bounded only by the 5 s total (pinned by `Stalled_response_body_is_bounded_by_total_timeout`, which asserts a single call).
  - **Retried** (one retry, jittered): network errors, attempt timeouts, 5xx, 408 and 429.
  - **Not retried:** other 4xx, a stalled or failed body read, an oversized body (64 KB cap), an `Age` header, an invalid payload, and the total timeout.
  - No employee data is ever sent.
- **Freshness honesty (M4).**
  - Rejecting the `Age` header detects responses that carry it; it does not guarantee that every accepted response is uncached (a cache that omits `Age` is undetectable).
  - The provider offers no cryptographic or verifiable proof of freshness. Server-clock skew is logged for diagnostics only.
  - Deterministic time substitutes exist only in the test projects. `BannedApiAnalyzers` forbids `DateTime.Now/UtcNow/Today`, `DateTimeOffset.Now/UtcNow` and `TimeProvider.System` in Domain and Application at compile time (`src/BannedSymbols.txt`).
- **`Cache-Control: no-cache` on provider requests: not added (M4).** The M0 evaluation saw 2 out of 2 requests with the header return 502. A probe on 2026-12-05 (10 requests, 2 s apart, interleaved) saw 4 × 200 + 1 × 502 without the header and 5 × 200 with it. The 502s look intermittent and the header is neither proven harmful nor useful, so the known-working request is kept.
- **Limitations.**
  - TimeAPI.io publishes no SLA, rate limits, commercial terms or freshness guarantee.
  - A production deployment needs a contracted provider behind the same `IExternalTimeSource` port.
- **Implementation notes (M2).**
  - `Microsoft.Extensions.Http.Resilience`: one retry (200 ms, jittered) and a per-attempt timeout of 2 s. `Retry-After` from the provider is ignored, because the 5 s total bound applies regardless.
  - The client's own linked `CancellationTokenSource` enforces the total bound and also covers reading the body. Only cancellation by the caller (client disconnect) propagates; every other failure maps to 503.
  - **Defect found by tests:** after the last attempt times out, Polly throws `TimeoutRejectedException`, which is neither a `TimeoutException` nor an `OperationCanceledException`. The first version let it escape, which would have produced a 500. It now maps to 503 `time.provider_unavailable`.
  - 503 responses carry `Retry-After: 5`.
  - Options are validated at startup: HTTPS base URL, positive timeouts, attempt timeout ≤ total timeout ≤ 30 s, at most 3 retries.

## D6. Architecture: pragmatic Clean Architecture

- **Structure.** Domain, Application, Infrastructure and Api projects, plus unit and integration test projects. Endpoints call application services directly (Minimal APIs).
- **Rejected.**
  - **MediatR:** commercially licensed since v13, and the indirection isn't worth it for about 8 use cases.
  - **Generic repository / unit-of-work:** `DbContext` already plays that role.
- **Narrow store interface.** One intention-revealing interface hides the SQL Server specifics (lock hints, conditional updates, constraint-violation translation) from the Application layer. It is covered by real SQL Server integration tests.
- **Package versions (M1).**
  - Target .NET 10 LTS, not .NET 11, even though 11.0 packages are available.
  - Microsoft packages were first pinned to 10.0.10 to match the installed runtime. NuGet audit, with warnings treated as errors, then blocked the build on known-vulnerable transitive packages: `Microsoft.OpenApi` 2.0.0 and `System.Security.Cryptography.Pkcs` 9.0.4, which come in through `Microsoft.Data.SqlClient`.
  - Moving to the latest 10.0 patch (10.0.15) fixed both. No warnings were suppressed.
  - Versions are managed centrally in `Directory.Packages.props`.
  - Tests use xUnit v3 (3.2.x) and Testcontainers 4.14.

## D7. Admins create regular employees only

- `POST /api/employees` has no role field, and every created account is an `Employee`. The company is always the admin's own.
- CompanyAdmin accounts come only from seeding or provisioning, so role escalation through the API is impossible.

## D8. Identifiers and email uniqueness

- **Identifiers.** UUID v7 (`Guid.CreateVersion7()`), which can't be enumerated. SQL Server orders `uniqueidentifier` values differently from v7, so the sequential benefit is partial. That is accepted at this scale.
- **Email.** A unique index on Identity's `NormalizedEmail`, plus `RequireUniqueEmail`. A concurrent duplicate surfaces as a unique-index violation, which maps to 409.

## D9. Multi-tenancy: shared database, explicit scoping

- **Approach.**
  - Every query and command takes the authenticated `companyId`, resolved from the database.
  - The composite foreign key `(CompanyId, EmployeeId) → Employees(CompanyId, Id)` makes a cross-tenant shift impossible in the database.
  - Resources belonging to another company return 404.
- **Rejected.** EF global query filters as the primary mechanism (they hide behavior). They could be added later as defense in depth.

## D10. Migrations and seeding

- **Development and Compose.** Migrations apply at startup only when `Database:MigrateOnStartup=true`. The demo seed (two companies) runs only in Development with `Seed:Enabled=true`.
- **Production.** Generate an idempotent script with `dotnet ef migrations script --idempotent`, review it, and apply it.
- **Local configuration.**
  - No credential-bearing connection string is committed. The API reads `ConnectionStrings:Attendance` from user-secrets or the `ConnectionStrings__Attendance` environment variable.
  - The Compose SA password defaults to the labelled local-only demo value `LocalDemoOnly_Passw0rd!` and can be overridden in a git-ignored `.env` (M4B, D17). SQL Server applies it only when the data volume is first created.
  - SQL Server is not published in the reviewer stack. The developer override (`docker-compose.dev.yml`) publishes it on `127.0.0.1:14333` only.
  - The demo-account password is intentionally public. It applies only to the Development seed.
- **Design-time targeting (corrected in M4B).**
  - **Finding:** the EF design-time factory used an implicit fallback connection string (`Server=localhost;…;Integrated Security=true`). During M4A `dotnet ef database update` therefore ignored user-secrets and created an empty `Attendance_DesignTime` database on an unrelated local SQL Server instance.
  - **Decision:** the factory has **no connection string**. A connection interceptor turns any attempt to open a connection without one into an explanatory error. Commands that never connect keep working: `migrations add`, `migrations script [--idempotent]`, `migrations has-pending-model-changes` and `migrations remove --force`. Commands that touch a database (`database update`, `database drop`, `migrations remove` without `--force`) require `--connection "<target>"`. `migrations list` still lists migrations but cannot show their applied status.
  - **Supported paths:** in Development, starting the API applies migrations; everywhere else, apply a reviewed idempotent script, or run `database update --connection` against an explicitly named target.
  - **Verified:** without `--connection`, `database update` fails with the new message (exit 1). With `--connection`, it applied all migrations to a disposable SQL Server container that was then removed. Scaffolding and script generation still work.

## D11. Frontend: plain React, server-formatted Zurich time, reconcile instead of retry

- **Context.** The backend is the focus. The UI must still cover the full employee and administrator workflow, cleanly and responsively.
- **Alternatives.**
  - (a) Router, data-fetching and component libraries (React Router, TanStack Query, a UI kit).
  - (b) Plain React with a small hash-based navigator, one `useLoad` hook and one stylesheet.
- **Decision.** (b). The only runtime dependencies are `react` and `react-dom`. Fewer moving parts to review and secure, and nothing here needs a library's caching or routing features.
- **Time display.**
  - The server sends each instant as UTC (`…Z`) and as Europe/Zurich with its offset (`…+01:00`). The UI only re-arranges the components of the Zurich string (`dd.MM.yyyy HH:mm:ss UTC+01:00`).
  - The browser's time zone and clock never influence what is shown, and the client never sends a timestamp.
  - Durations come from the server (computed from UTC instants). Overnight shifts are marked "+1 day".
  - There is no live "elapsed time" counter, because it would need the browser clock.
- **Mutations.**
  - Buttons are disabled while a request runs; a ref also blocks a second click in the same frame.
  - Mutations are never retried automatically. After every attempt (success, conflict, provider failure or unknown outcome) the page re-reads the status and history from the server.
  - Error codes map to specific messages, for example "nothing was recorded" for `time.*` and "already closed, possibly from another tab" for conflicts.
  - Deactivation uses an inline confirmation instead of a browser `confirm()` dialog.
- **Loading states.** When a list's inputs change (date range, employee filter, page), it shows a loading state until the new response arrives; results for the previous inputs are never shown under the new filters. A plain refresh with unchanged inputs keeps the current data visible (corrected after the independent review; `useLoad` in `frontend/src/hooks.ts`).
- **Sessions.** Any 401 from an authenticated call (expiry, deactivation, sign-out elsewhere) returns the user to the sign-in page with an explanation. An invalid antiforgery token is refreshed, and the user is asked to repeat the action.
- **Limitations.** No frontend unit tests: the UI was verified in a real browser (see AI_COLLABORATION entry 8) and, since M4C, by the Playwright smoke suite (D15). The employee filter drop-down loads all employees (pages of 100), which suits companies of this size.

## D12. Hardening from the M3 code and security review

- **Findings fixed (with regression tests):**
  - Unparseable query or route values (`from=not-a-date`, `employeeId=abc`) and malformed JSON bodies returned **500**. The exception handler now maps `BadHttpRequestException` to its own status (400) with code `request.invalid` and a generic detail.
  - `to=9999-12-31` overflowed `DateTime`, and `page=2147483647` overflowed the row offset; both returned 500. Dates are now limited to 2000-01-01 … 2100-12-31 and `page` to 100,000.
  - API responses were cacheable and had no basic security headers. They now carry `Cache-Control: no-store` (personal and attendance data), `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY` and `Referrer-Policy: no-referrer`.
  - In a narrow race (deactivated between credential verification and sign-in), login returned 401 but left the new auth cookie set. It now signs out in that branch. The per-request membership check had already made that cookie unusable.
  - Frontend: a double click within one frame could send two Clock In requests. The server rejected the second with 409, and a synchronous guard now prevents it.
- **Reviewed without changes:**
  - Logs contain IDs only: no emails, names, passwords or tokens. Provider requests carry no employee data.
  - All tenant-scoped queries filter by the membership's `CompanyId`.
  - React escapes all output (no `dangerouslySetInnerHTML`).
  - Antiforgery covers every unsafe method in the `/api` group.

## D13. M4 "Production Excellence": why it exists

- **Context.** The data will feed salary calculations. M0–M3 are correct under normal use; M4 makes the product correct under realistic failures (retries and lost responses, concurrent devices, an unreliable provider, operator blind spots) and deliverable to a reviewer with one command.
- **Scope.** Grouped M4A (core correctness, mandatory), M4B (Docker reviewer stack, mandatory), M4C (metrics, E2E, load; bounded) and M4D (admin summary, documentation; bounded), with a review checkpoint after each group. No new infrastructure, and no business scope beyond a read-only summary.
- **Plan.** `.claude/plans/m4-production-excellence.md` (Revision 2 is authoritative; Revision 1 is kept as an appendix).

## D14. Tenant-safe audit references

- **Context.** `Employees.CreatedByEmployeeId` and `DeactivatedByEmployeeId` had no foreign key, so they could reference a non-existent employee or another tenant's employee.
- **Decision.** Two self-referencing composite FKs onto `AK_Employees_CompanyId_Id`: `FK_Employees_CreatedBy_SameCompany (CompanyId, CreatedByEmployeeId)` and `FK_Employees_DeactivatedBy_SameCompany (CompanyId, DeactivatedByEmployeeId)`, both `NO ACTION`. NULL values (seeded administrators) are not checked, by SQL Server's FK semantics.
- **Also.** Employee-scoped queries that filtered by `EmployeeId` only now also filter by `CompanyId` (defense in depth; the employee ID was already resolved from the membership).
- **Migration.** `AuditForeignKeys` adds both FKs `WITH CHECK`. Existing development and seed data satisfy them. Before applying it to any other database, check: `SELECT e.Id FROM Employees e LEFT JOIN Employees c ON c.CompanyId = e.CompanyId AND c.Id = e.CreatedByEmployeeId WHERE e.CreatedByEmployeeId IS NOT NULL AND c.Id IS NULL` (and the same for `DeactivatedByEmployeeId`) returns no rows.
- **Tests.** Raw SQL in `DatabaseConstraintTests`: cross-company creator, non-existent creator, cross-company deactivator, deleting a referenced creator (all 547), and NULL accepted.

## D15. Operational metrics, browser automation and load verification (M4C)

- **Metrics (System.Diagnostics.Metrics, no new infrastructure).**
  - Meter `Attendance`, counter `attendance.mutations` (`{request}`): exactly one measurement per Clock In / Clock Out request, recorded in the endpoint. Tags: `operation` (`clock_in`, `clock_out`), `outcome` (`recorded`, `replayed`, `rejected`, `provider_failure`, `cancelled`) and, for failures, `error.type` = the stable ProblemDetails code (a fixed set of constants, for example `attendance.already_clocked_in` or `request.idempotency_key_invalid`). `provider_failure` covers every 503-class (`ErrorKind.Unavailable`) error, including `time.inconsistent`. `cancelled` means the client aborted the request, not a system failure. Unhandled exceptions are not counted here; they appear as 500s in the built-in `http.server.request.duration`.
  - Meter `Attendance.TimeProvider`, histogram `attendance.time_provider.duration` (s): one measurement per complete provider operation (all retries, body read, parsing and validation), tag `outcome` = `success`, `timeout`, `http_error`, `network_error`, `invalid_response` or `cancelled` (caller cancellation, never counted as a failure). An oversized body surfaces as `network_error`, because HttpClient reports it as `HttpRequestException`. Per-attempt latency comes from the built-in `http.client.request.duration`.
  - **Cardinality:** no IDs, keys, emails, URLs or exception messages as tags; the tests assert the allowed tag keys.
  - **Consumption:** locally `dotnet-counters monitor -n Attendance.Api --counters Attendance,Attendance.TimeProvider`; in production the OpenTelemetry SDK with an OTLP exporter (`AddMeter("Attendance", "Attendance.TimeProvider")`), which is not installed here. Example alerts: provider failure ratio above 5 % over 5 minutes, provider p95 above 2 s, a spike in `attendance.concurrent_modification`, a sustained replay rate (client network trouble).
- **Browser automation (Playwright for .NET, test-only).** An explicit `Category=E2E` suite in the integration test project: the real API on **Kestrel over HTTPS** (an in-memory self-signed loopback certificate) serving `frontend/dist` through the production static hosting (D17), real authentication and Testcontainers SQL Server in the `Testing` environment (Secure cookies), and the test-only fake time source. The planned Kestrel spike succeeded, so no container-based fallback was needed. Lost responses are produced with Playwright routing after the server committed. For the lost logout response the browser's exact request is forwarded out of band, because `route.fetch()` shares the browser's cookie jar and would apply the cookie deletion. A trace is kept only for failing tests. Separate CI job `e2e`.
- **Load verification.** An explicit `Category=Load` test, in process (TestServer, no Kestrel or network) with a fixed 50 ms simulated provider latency; results and limits are in `docs/PERFORMANCE.md`. Not run in CI and not a capacity statement.
- **Dependencies added (test projects only):** `Microsoft.Extensions.Diagnostics.Testing` (`MetricCollector<T>`) and `Microsoft.Playwright`.

## D16. Administrator attendance summary (M4D)

- **Context.** Administrators need period totals, not only a paginated list. The data will later feed payroll, so the summary must be exact and must not imply a payroll policy.
- **Endpoint.** `GET /api/attendance/summary?from&to[&employeeId]`, CompanyAdmin only. `from` and `to` are required Zurich dates, 2000-01-01 … 2100-12-31, `to >= from`, at most 366 days (bounds the cost of the aggregate). Invalid input returns 400 `request.invalid`. An `employeeId` from another company returns 404 `employee.not_found`, the same as for an unknown ID.
- **Semantics.**
  - A shift belongs to the period of its **Zurich clock-in date**, the same rule as the history filter. Its **full** duration counts on that date. Overnight and DST shifts are not split across days: splitting is a payroll policy decision, not a reporting one.
  - Worked time is the sum of the exact UTC durations of **closed** shifts, in 100 ns ticks (the `datetime2(7)` resolution), as `bigint`. The sum is converted to whole seconds **once**, rounding down, per row and for the totals; the total comes from the exact tick sums, not from adding rounded rows.
  - **Exact tick arithmetic (corrected after the independent review).** `DATEDIFF` counts unit boundaries crossed, not elapsed time, so the first implementation (`DATEDIFF_BIG(microsecond, …)`) reported 08:00:00.0000001 → 08:00:01.0000000 (0.9999999 s) as 1 s. Each duration is now `days × 864,000,000,000 + (time-of-day ticks of the clock-out − time-of-day ticks of the clock-in)`: whole days come from an exact date difference, and each time-of-day value is `DATEDIFF_BIG(nanosecond, <that day's midnight>, <instant>) / 100`, which is exact because stored values are whole multiples of 100 ns. **Overflow:** a time-of-day value is at most 8.64e13 ns; the longest duration `datetime2` can represent (about 3.65 million days) is about 3.2e18 ticks, within `bigint` (9.2e18). A single `DATEDIFF_BIG(nanosecond)` over the whole interval was rejected because it overflows beyond about 292 years. The ticks-per-day constant is cast to `bigint`, because a bare literal is `numeric(12,0)` and would turn the sum into `decimal`.
  - Open shifts are **counted** separately and contribute no time: their end is unknown, and the server clock must never stand in for it (invariant 1).
  - Inactive employees with shifts in the period are included and marked. Employees without shifts in the period are omitted.
- **Implementation.** One parameterised, tenant-scoped aggregate (`Database.SqlQuery` with an explicit `CompanyId` predicate, joined to `Employees` on `(CompanyId, Id)`), served by the existing `IX_WorkShifts_Company_ClockIn` index. It is independent of history pagination, and the browser never sums anything. The UI shows the table above the company history once both dates are set, with hours and minutes (`h:mm`, rounded down) and a total row.
- **Out of scope.** Payroll rules (breaks, overtime, rounding policies, day splitting), an employee self-summary, CSV export.
- **Tests.** `IntegrationTests/AttendanceSummaryTests`: 26 shifts with a history page of 5 (pagination independence), open shifts counted but not timed, an inactive employee included, the employee filter, an overnight shift on its clock-in date only, a DST fall-back shift of 3 h, sub-second sums rounded once (3 × 0.4 s = 1 s; 1.2 s + 3599.999999 s = 3601 s), exact 100 ns durations (0.9999999 s = 0 s, also across UTC midnight; 10 × 0.9999999 s = 9 s; this test fails against the first, boundary-counting query), tenant isolation (empty result and 404), range validation, a full 366-day range, and authorization (403 for employees, 401 anonymous).

## D17. One-command local reviewer deployment (Docker Compose)

- **Context.** A reviewer must be able to run the complete product with only Docker and internet access: no .NET SDK, Node.js, SQL Server tools, user-secrets or provider API key.
- **Decision.** `docker compose up --build`, then `http://localhost:8080`.
  - **Image** (`Dockerfile`, multi-stage): `node:22-alpine` builds the SPA from the lockfile; `sdk:10.0` (10.0.404, satisfies `global.json`) restores and publishes the API with the same build rules (warnings as errors, central packages, banned-API analyzer); the runtime is `aspnet:10.0` (Ubuntu 24.04, tzdata present) running as the non-root `app` user (uid 1654) on port 8080, with the SPA in `wwwroot`. `.dockerignore` excludes `.env*`, `.git`, `.claude`, docs, tests and build output. No secret is baked into any layer; the connection string is supplied at runtime.
  - **Same-origin hosting:** `UseDefaultFiles` + `UseStaticFiles` before authentication. `index.html` is `no-cache`; hashed `/assets/*` are `public, max-age=31536000, immutable`. **No SPA fallback**: the SPA uses hash navigation, so unknown paths, including `/api/...`, stay 404 ProblemDetails. Without a `wwwroot` (local development) nothing changes.
  - **CSP** on every non-API response: `default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. The SPA has no inline scripts or styles; verified in Chrome with no console violations.
  - **Compose:** `sqlserver` has no published ports (internal network only), a `sqlcmd` health check and the existing volume key `attendance-sqldata`; `app` waits for `service_healthy`, has its own readiness health check (bash `/dev/tcp`, since the runtime image has no curl), is published on `127.0.0.1:8080` only, persists Data Protection keys in `attendance-dpkeys`, and restarts `unless-stopped`.
  - **Environment:** the existing `Development` environment, not a new one. Every relaxation (automatic migrations, demo seed, cookies over HTTP, OpenAPI) is already guarded by `IsDevelopment()`; a new environment name would widen those guards.
  - **Credentials:** `${MSSQL_SA_PASSWORD:-LocalDemoOnly_Passw0rd!}`, labelled local-only and overridable in `.env`. It guards a database that is not reachable from outside the Compose network. An auto-generated credential was rejected (extra init container, no real gain here).
  - **Developer workflow:** `docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d sqlserver` publishes SQL on `127.0.0.1:14333` for `dotnet run` and Vite hot reload. Removing `container_name` makes Compose recreate an existing dev container once under the project name; the volume and data are kept (verified with identical row counts after a backup).
  - **CI:** the `container-smoke` job runs `docker compose -p ci up -d --build --wait` from a clean checkout and `scripts/container-smoke.sh`. The script checks readiness, the SPA with CSP and cache headers, the 404 problem for unknown API routes, antiforgery-protected demo login, 401 for anonymous access, the non-root process and the unpublished SQL port. It performs no Clock In/Out, so CI never depends on the live provider; the real provider is verified in the manual walkthrough.
- **Not a production deployment.** Production needs HTTPS/TLS termination, the `Production` environment (no seed, explicit migrations, Secure cookies), a secret store, a least-privilege SQL login instead of `sa`, protected and shared Data Protection keys, and `ForwardedHeaders` behind a proxy.

## D18. Future: append-only attendance corrections (design note, not implemented)

- **Context.** A forgotten clock-out stays open and blocks deactivation (D2), and there is no way to correct a wrong record. Payroll will need one.
- **Direction.** An append-only `AttendanceCorrections` record per shift (proposed value, reason, requester, approver, state) that never overwrites the provider timestamps. Payroll would read an *effective* view: the provider values, overlaid by approved corrections, with both kept for audit. A corrected value would be marked as such and never presented as provider-sourced.
- **Why not now.** It requires business decisions that are out of scope: who may request and approve, how missing attendance is treated, how corrections interact with payroll periods that are already closed.

## Edge cases (behaviour by design)

| Case | Behaviour |
|---|---|
| Double click / two tabs / two devices | Each press is a new key; state invariants let one win, the other gets 409, and the UI re-reads the status (D1) |
| Lost response | The UI keeps the operation's key, looks it up read-only, and offers an explicit same-key retry if it is not confirmed; it never retries automatically (D1) |
| Retry with the same `Idempotency-Key` | Replay of the committed request with `Idempotent-Replayed: true`; no write, no provider call, also while the provider is down |
| Same key for another operation or shift | 422 `attendance.idempotency_key_reused`; nothing written |
| Delayed Clock Out retry for an old shift | 409 `attendance.shift_already_closed`; a later shift is never affected (explicit shift ID) |
| Provider timeout, outage, 5xx/429, invalid or cached response | 503 with `Retry-After`, nothing persisted, bounded at about 5 s in total |
| Provider instant earlier than the last clock-out or than the clock-in | 503 `time.inconsistent`; nothing persisted or adjusted |
| Overnight shift | Valid; belongs to its Zurich clock-in date for filtering; shown as "+1 day" |
| DST fall-back (the repeated 02:00–03:00 hour) | Unambiguous: every displayed time carries its offset; durations use UTC |
| Zero-length shift | Allowed (`ClockOut >= ClockIn`) |
| Deactivation with an open shift / of yourself | 409; history is always kept (soft deactivation) |
| Clock In racing deactivation | Serialized by the employee row lock; an inactive employee never ends up with an open shift |
| Deactivated employee with an open browser session | Rejected on the next request (401); the UI returns to sign-in |
| Cross-tenant ID guessing | 404, the same response as for a non-existent ID |
| Summary period with an open shift | Counted under open shifts; not included in worked time (D16) |
| Summary for an overnight or DST shift | Full exact UTC duration on its Zurich clock-in date; not split (D16) |

## Known limitations

- **Idempotency covers committed successes only.** A much later duplicate of a request that was *rejected* executes as a new intent, still subject to every state invariant (D1).
- **Logout is per browser.** A copied cookie stays valid until expiry; only deactivation revokes all copies immediately (D3).
- **No correction workflow.** A forgotten clock-out stays open and blocks deactivation; there is no audited way to fix it yet (D2, design note D18).
- **Deadlocks** are not proven impossible; a victim gets 409 and is not retried (D2). No test forces SQL error 1205.
- **TimeAPI.io** has no SLA and no published rate limits; it is suitable for this assessment, not for production (D5).
- **Login timing.** A non-existent email returns faster than a wrong password (no password hash is computed), which allows slow, rate-limited account enumeration.
- **Rate limiting** is per client IP and only on login; behind a reverse proxy it needs `ForwardedHeaders`.
- **Scale assumptions.** Offset pagination, and the full employee list loaded for the filter drop-down.
- **The Docker stack is local-only** (D17): Development environment, cookies without `Secure` over HTTP, `sa` login, Data Protection keys unencrypted on a volume. It is a reviewer convenience, not a deployment.
- **No frontend unit tests.** Browser behaviour is covered by the explicit Playwright smoke suite (D15), which runs in CI but not in the default local `dotnet test` run.
- **Summary rounding.** Worked time is reported in whole seconds (API) and `h:mm` (UI), both rounded down once from the exact sum. Payroll rules are deliberately absent (D16).
- **Load evidence is bounded** (D15, `docs/PERFORMANCE.md`): one local machine, in-process host, simulated provider latency.
