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
| Duplicate requests | Rejected based on current state (D1); full request idempotency deferred |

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
| AC11 | A clean checkout can be set up and run following README instructions only |

## 4. Scope boundaries

- **In scope (P0):** see plan Revision 2 §R2.4.
- **Deferred if time is short:** GitHub Actions CI, containerised frontend, per-user mutation rate limit, Idempotency-Key, Scalar UI, employee detail page, frontend unit tests.
- **Out of scope:** payroll calculation, billing/onboarding, attendance corrections workflow, password reset, breaks, reporting/exports, mobile apps.

## 5. Requirement-to-test traceability

_Filled in as tests are implemented (milestones M1–M3)._

| Criterion | Tests |
|---|---|
| AC2 (atomic provisioning) | `IntegrationTests/EmployeeProvisioningTests` (create, rollback on failed employee insert, duplicate email, concurrent duplicate email) |
| AC7 | `UnitTests/Domain/WorkShiftTests` (clock-out before clock-in, closed shift not overwritten); DB check constraints — integration tests pending (M2) |
| AC8 (login/cookies) | `IntegrationTests/AuthenticationTests.Inactive_employee_cannot_log_in`, `Cookie_issued_before_deactivation_is_rejected_immediately`; `UnitTests/Domain/EmployeeTests` |
| AC10 (CSRF, auth) | `IntegrationTests/AuthenticationTests` (missing token, stale pre-login token, unauthenticated 401, lockout, logout) |
| Zurich time / DST | `UnitTests/Domain/ZurichTimeTests`, `WorkShiftTests` (overnight, spring-forward, fall-back) |
| AC1, AC3–AC6, AC9, AC11 | _pending (M2–M3)_ |
