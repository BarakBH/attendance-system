# Requirements

## 1. Mandatory assignment requirements

| ID | Requirement |
|---|---|
| R1 | Backend ASP.NET Core, database Microsoft SQL Server, frontend ReactJS (simple functional UI) |
| R2 | Multi-tenant architecture supporting multiple companies; each company manages its own employees |
| R3 | Employees can clock in and clock out |
| R4 | Every Clock In / Clock Out timestamp originates from an external time API for Europe/Zurich. Browser, server, database, cached or locally generated timestamps must never substitute |
| R5 | Attendance data suitable for future payroll processing (payroll calculation out of scope) |
| R6 | Deliverables: GitHub repository with authentic history, README (incl. database initialisation), DECISIONS.md, production readiness section, CLAUDE.md, `.claude/` directory, implementation plans, evidence of AI-assisted development and human review |

## 2. Assumptions

| Topic | Assumption |
|---|---|
| Identity | One login email = one identity = one employee in one company (globally unique normalised email) |
| Roles | `CompanyAdmin` and `Employee`. Admins are employees too and may clock in |
| Admin creation | Admins create regular employees only; no role field. Admin accounts come from seed/provisioning |
| Company provisioning | Development seed creates two demo companies. Production onboarding is out of scope |
| Shifts | Zero-length shifts allowed (`ClockOut >= ClockIn`); overnight shifts valid; breaks and manual corrections out of scope |
| Deactivation | Soft only; rejected while the employee has an open shift |
| History filter | `from`/`to` are Europe/Zurich calendar dates applied to the clock-in instant; overnight shifts belong to their start date |
| Duplicate requests | Rejected based on current state, plus durable request idempotency with a required `Idempotency-Key` (D1, M4) |

## 3. Acceptance criteria

| ID | Criterion |
|---|---|
| AC1 | An employee can log in, see current status, clock in, clock out and see their history with Zurich-local times including offset |
| AC2 | An admin can list, create and deactivate employees of their own company and view company attendance history; employee creation is atomic (Identity user and Employee committed together or not at all) |
| AC3 | Any access to another company's resources returns 404; employees cannot access admin endpoints (403) or other employees' shifts |
| AC4 | Each successful mutation persists exactly the validated external timestamp (UTC instant + offset + source + raw value) |
| AC5 | Provider timeout / outage / invalid response → 503 and no attendance change |
| AC6 | At most one open shift per employee, enforced under concurrent requests and by the database |
| AC7 | Clock Out cannot precede Clock In; a closed shift cannot be modified |
| AC8 | Inactive employees cannot log in, use previously issued cookies, or mutate attendance; history is preserved |
| AC9 | Deactivation with an open shift returns 409; Clock In racing deactivation never leaves an inactive employee with an open shift |
| AC10 | All state-changing endpoints require authentication (except login) and a valid antiforgery token |
| AC11 | A clean checkout can be set up and run following README instructions only; with Docker alone via `docker compose up --build` (M4B) |
| AC12 | An admin can see per-employee totals for a Zurich date range: exact worked time of closed shifts, open shifts counted separately, inactive employees with history included, independent of history pagination, tenant-scoped (M4D, D16) |

## 4. Scope boundaries

- **In scope (P0):** see plan Revision 2 §R2.4.
- **Delivered from the optional list:** GitHub Actions CI; in M4 also durable `Idempotency-Key` handling (D1), the one-command Docker stack with the SPA served by the API (D17), metrics, the Playwright browser suite and bounded load verification (D15), and the admin attendance summary (D16).
- **Deferred:** per-user mutation rate limit, Scalar UI, employee detail page, frontend unit tests, employee self-summary, CSV export.
- **Out of scope:** payroll calculation (including breaks, overtime and rounding rules), billing/onboarding, attendance corrections workflow (design note D18), password reset, mobile apps.

## 5. Requirement-to-test traceability

Automated tests: `dotnet test Attendance.slnx` (unit tests and SQL Server integration tests). "Browser" refers to the manual end-to-end verification in Chrome recorded in `docs/AI_COLLABORATION.md`, entry 8; since M4C the explicit Playwright suite (`Category=E2E`, CI job `e2e`) automates the main browser flows.

| Criterion | Tests |
|---|---|
| AC2 (atomic provisioning) | `IntegrationTests/EmployeeProvisioningTests` (create, rollback on failed employee insert, duplicate email, concurrent duplicate email) |
| AC1 (API) | `IntegrationTests/AttendanceTests` (full day with two shifts, status, history newest first, Zurich offset in responses, Zurich-date filter, query validation). Browser: login, status, shift start, Clock In/Out against the real TimeAPI.io, history with offsets, overnight "+1 day", DST shift, date filter, pagination, logout |
| AC2 (admin) | `IntegrationTests/EmployeeAdministrationTests` (create with role field ignored, duplicate email, validation, deactivation and revocation, self-deactivation, active-only listing); company history in `TenantIsolationTests`. Browser: employee table, create with client-side and duplicate-email feedback, deactivate with confirmation, 409 for a clocked-in employee, company history with employee and date filters |
| AC3 | `IntegrationTests/TenantIsolationTests` (another employee's shift → 404 in the same and in another company; admin cross-tenant get, deactivate and history → 404; company history scoped; employee calling admin endpoints → 403) |
| AC4 | `IntegrationTests/AttendanceTests.Clock_in_persists_exact_provider_timestamp_and_round_trips_as_utc`; `UnitTests/Application/AttendanceServiceTests` (timestamp passed to the store unchanged) |
| AC5 | `UnitTests/Time/TimeApiIoTimeSourceTests` (validation, 5xx/429 retry, timeouts, stalled body, Age header, caller cancellation); `IntegrationTests/AttendanceTests` (provider failure → 503 with no rows, invalid response on clock-out → shift stays open) |
| AC6 | `IntegrationTests/AttendanceTests` (duplicate and 10× parallel Clock In); `DatabaseConstraintTests` (raw-SQL second open shift → unique index violation) |
| AC7 | `UnitTests/Domain/WorkShiftTests`; `IntegrationTests/AttendanceTests` (duplicate, 10× parallel and delayed Clock Out; provider instant before the last clock-out); `DatabaseConstraintTests` (check constraint, composite tenant FK) |
| AC8 (login/cookies) | `IntegrationTests/AuthenticationTests.Inactive_employee_cannot_log_in`, `Cookie_issued_before_deactivation_is_rejected_immediately`; `EmployeeAdministrationTests` (session rejected after deactivation through the API); `UnitTests/Domain/EmployeeTests` |
| AC9 | `IntegrationTests/EmployeeAdministrationTests` (409 with an open shift); `AttendanceTests.Clock_in_racing_deactivation_is_rejected_inside_the_transaction` |
| AC10 (CSRF, auth) | `IntegrationTests/AuthenticationTests`; `AttendanceTests.Clock_in_requires_antiforgery_token_and_authentication` |
| Zurich time / DST | `UnitTests/Domain/ZurichTimeTests`, `WorkShiftTests`; `IntegrationTests/AttendanceTests.Shift_across_dst_fall_back_keeps_offsets_and_utc_duration` |
| Live provider | `UnitTests/Time/LiveTimeApiTests` (explicit; excluded from the default run) |
| AC11 | Clean-checkout verification (AI_COLLABORATION entry 8): fresh copy of the repository, new database, README steps only; CI workflow `.github/workflows/ci.yml` |
| Robustness (D12) | `AttendanceTests.Invalid_history_queries_return_validation_problem` (overflow and unparseable values); `EmployeeAdministrationTests` (malformed admin queries, malformed JSON, `no-store` and security headers) |
| Frontend failure handling | Browser: provider unreachable → "nothing was recorded" message and no shift; conflict from another tab → message and refreshed status; deactivated session → back to sign-in |
| Tenant isolation (UI) | Browser: the Fabrikam admin sees only Fabrikam employees and shifts; direct API calls with Contoso IDs → 404 |
| Idempotency (D1, M4) | `IntegrationTests/IdempotencyTests` (lost-response and delayed replays, replay while the provider is down, key not poisoned by a provider failure, 422 reuse across operations and shifts, independent keys per employee and tenant, deactivated replay → 401, invalid headers → 400, 10× parallel same-key Clock In and Clock Out, same key raced across operations, commit between lookup and pre-check via a command interceptor, atomic rollback of shift + ledger, pre-ledger shift closable, lookup endpoint); `DatabaseConstraintTests` (ledger PK 2627, one entry per event 2601, ownership and tenant FK 547, operation check, referenced shift not deletable); `UnitTests/Application/AttendanceServiceTests` (decision table) |
| Audit references (D14) | `DatabaseConstraintTests` (cross-company and non-existent creator, cross-company deactivator, referenced creator not deletable, NULL accepted) |
| Clock ban (invariant 1) | Compile time: `BannedApiAnalyzers` in Domain and Application (`src/BannedSymbols.txt`) |
| Same-origin hosting (D17) | `IntegrationTests/StaticHostingTests` (index revalidated with CSP, immutable assets, unknown `/api` routes → 404 problem without CSP, no SPA fallback) |
| One-command reviewer stack (D17) | CI job `container-smoke` (`scripts/container-smoke.sh`: readiness, SPA/CSP/cache headers, demo login, 401, non-root, unpublished SQL port); fresh-copy walkthrough with persistence checks (AI_COLLABORATION entry 10) |
| Metrics (D15) | `UnitTests/Time/TimeProviderMetricsTests` (success, retried HTTP errors as one measurement, network, invalid payload, cached response, timeout bound, caller cancellation; only the `outcome` tag); `IntegrationTests/AttendanceMetricsTests` (recorded, replayed, rejected with code, invalid key, provider failure, client-cancelled request; allowed tag keys only) |
| Browser behaviour (D15) | `IntegrationTests/EndToEnd` (explicit, CI job `e2e`): employee flow and history; committed Clock In with a lost response reconciled after a reload (1 POST, 1 provider call, 1 shift); explicit same-key retry of a committed Clock Out (replay header, identical key, unchanged timestamps); sign-out never sent and sign-out processed with the response lost (panel, real cookie and `/api/auth/me` state), then a confirmed sign-out; admin validation, creation, sign-in of the new employee, deactivation ending that session on its next request; tenant isolation in the UI and by direct requests (404); provider failure records nothing |
| Load and contention (D15) | `IntegrationTests/Load/BoundedLoadTests` (explicit): 0 unexpected errors, exactly one recorded event per contended burst, replays leave timestamps unchanged, SQL invariants; results in `docs/PERFORMANCE.md` |
| Attendance summary (D16, AC12) | `IntegrationTests/AttendanceSummaryTests`: totals over 26 shifts with a history page of 5 (pagination independence), open shifts counted not timed, inactive employee included, employee filter, overnight shift on its clock-in date only, DST fall-back shift = 3 h, sub-second precision rounded once, exact 100 ns durations (0.9999999 s reports 0 s, also across UTC midnight), tenant isolation (empty result, cross-tenant employee 404), invalid ranges 400, 366-day range accepted, 403/401; UI verified in the README screenshots |
| Explicit migration target (D10) | Manual: `dotnet ef database update` without `--connection` fails with an explanatory error (AI_COLLABORATION entry 10) |
