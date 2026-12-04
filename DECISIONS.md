# Architectural Decisions

Short records of the significant decisions. Each entry is approved by the developer. Entries are updated when a decision is revised, and implementation and test references are added as the code lands. The full reasoning is in `.claude/plans/senior-backend-engineering-serene-snowglobe.md`.

---

## D1. Duplicate prevention: state-based now, `Idempotency-Key` deferred

- **Context.** Double-clicks, retries, multiple devices and lost responses can all produce duplicate Clock In or Clock Out requests.
- **Alternatives.**
  - (a) Prevent duplicates from the current shift state, enforced by the database.
  - (b) Full request idempotency: store each request key with its response.
- **Decision.** (a) is P0:
  - A filtered unique index allows only one open shift per employee.
  - Clock Out is bound to an explicit `shiftId`, and the update only applies while `ClockOutUtc IS NULL`.
  - A conflict returns 409, and the client reconciles through `GET /api/attendance/me/current`.
  - The frontend never retries a mutation automatically.

  (b) is P1, done only if time allows.
- **Trade-offs and limitations.**
  - State-based prevention guarantees the invariants, but it does not make a request idempotent.
  - A lost response leaves the client unsure whether its request committed. Re-reading the current state resolves this.
  - A **delayed Clock In replay** that arrives after the user has already clocked out would open a new shift. Only (b) prevents that.
  - A delayed Clock Out retry cannot close a later shift, because it targets the old shift's ID and gets 409.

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
  - References: `src/Attendance.Api/Program.cs`, `Security/CurrentEmployeeMiddleware.cs`, `Security/AntiforgeryValidationFilter.cs`. Tests: `tests/Attendance.IntegrationTests/AuthenticationTests.cs`.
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
- **Resilience.**
  - One overall timeout (5 s) covers sending the request, reading the body, parsing and validating.
  - Each attempt has its own timeout.
  - One retry with jitter on 5xx, 408, 429 and timeouts.
  - The response size is capped.
  - No employee data is ever sent.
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
  - The Compose SA password comes from a git-ignored `.env`, with a labelled placeholder in `.env.example`.
  - SQL Server is published on `127.0.0.1` only.
  - The demo-account password is intentionally public. It applies only to the Development seed.
