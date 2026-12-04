# AI Collaboration Log

How the project was engineered with AI assistance: proposals, reviews, decisions, corrections and verification. Entries are short and are added as work happens.

**Tooling disclosure.** Claude Code (Opus 5.5) is the main development tool throughout the project. ChatGPT was consulted while planning and reviewing the architecture. The developer combined that input into the architecture review feedback recorded below. All decisions were made and approved by the developer.

Plans and their revisions are kept in `.claude/plans/`.

---

## 1. Environment and repository baseline (2026-12-04)

- **Claude's contribution:**
  - Inspected the repository: one commit, only `.claude/settings.json` present.
  - Checked the toolchain: .NET SDK 10.0.302, dotnet-ef 10.0.10, Node 22, Docker 29.
  - At 21:10, observed that the Docker daemon was not running and that the `gh` CLI was not installed. Recorded Docker as a blocker.
- **Verification (before the M0 commit):**
  - The developer reported that Docker Desktop was running and Compose was verified.
  - Claude confirmed engine 29.1.2, Compose v2.40.3 and the `mssql/server:2022-latest` image.
  - The blocker is resolved.

## 2. External time provider selection

- **Claude's contribution:** Called the candidate endpoints directly instead of relying on their documentation.

  | Endpoint | Finding |
  |---|---|
  | TimeAPI.io legacy | Returns local time **without an offset**, which is ambiguous during the DST fall-back hour |
  | TimeAPI.io v1 | Returns an ISO timestamp with offset and `utc_offset_seconds`. Intermittent **502** responses observed. No caching headers on successful responses |
  | worldtimeapi.org | Unreachable |

  Recommended TimeAPI.io v1 with a bounded retry and safe failure.
- **Developer-approved decision:** TimeAPI.io v1 with no fallback provider (D5).
- **Outcome:** The observed 502s are recorded as the reason the client needs a retry and must persist nothing when the provider fails.

## 3. Architecture plan, Revision 1

- **Claude's proposal:**
  - shift-based data model
  - direct application services (no MediatR, no generic repositories)
  - a filtered unique index for open shifts
  - Identity with cookie authentication
  - duplicate prevention based on current shift state
  - blocking deactivation while a shift is open
  - logging server clock skew as a warning only
- **Architecture review feedback:**
  - Bind Clock Out to an explicit shift ID, so a delayed retry cannot close a later shift.
  - Coordinate the race between Clock In and deactivation through the database.
  - Old cookies must stop working after deactivation; periodic security-stamp validation alone is not enough.
  - Apply antiforgery to login and logout.
  - Validate provider responses strictly; the skew check never rejects a request.
  - Define tests for each area.
- **Developer-approved decisions:** D1–D4, with the refinements above.
- **Claude's contribution (gap analysis):** Compared the plan against the feedback and reported 8 gaps. They included a contradiction about admin role assignment, a missing test for successful deactivation, and an undefined session-expiration policy.

## 4. Architecture plan, Revision 2 and scope reduction

- **Architecture review feedback:**
  - Create the Identity user and the Employee in one transaction.
  - Lock the employee row first in every attendance and deactivation operation.
  - Fetch the external timestamp before opening the transaction, and re-check invariants inside it.
  - 8 h cookie with no sliding expiration.
  - A timeout that also covers reading the response body.
  - Preserve UTC through persistence and serialization.
  - Don't assume a retried provider response is newer.
  - Show the offset on displayed times so DST times can't be confused.
  - Verify browser login and database connectivity early.
- **Developer-approved decisions:**
  - D5, D6, D8, D9 and D10.
  - **D7 modified:** admins create regular employees only, with no role field.
  - Delivery budget reduced to about 8 hours of active developer time. CI, the frontend container, Idempotency-Key and Scalar are deferred if they threaten delivery.
- **Claude's contribution:**
  - Wrote Revision 2, keeping Revision 1 unchanged for traceability.
  - Merged the milestones into M0–M3.
  - Re-checked the provider's caching headers and documented what remains uncertain.
- **Outcome:** The developer approved Revision 2.

## 5. M0 review corrections

- **Architecture review feedback:**
  - Consistent lock ordering reduces deadlock risk but doesn't eliminate it.
  - Add atomic provisioning and rollback to the critical integration tests.
  - Refresh antiforgery tokens through a separate request after login and logout.
  - Make the roles in this log explicit.
- **Claude's contribution:**
  - Updated the plan, DECISIONS.md, REQUIREMENTS.md and CLAUDE.md:
    - a deadlock victim (SQL error 1205) maps to 409 and is not retried automatically with a timestamp that was already fetched
    - a provisioning rollback test and a duplicate-email race test were added
    - the follow-up `GET /api/auth/antiforgery` is explained: antiforgery tokens are bound to the user identity, which doesn't change within the login or logout request
  - Reviewed all M0 files for consistency and sensitive data.
- **Verification:**
  - Searching all files for credentials and personal data found nothing.
  - The superseded statements that remain exist only in the preserved Revision 1 of the plan.

## 6. M1 walking skeleton

- **Claude's contribution:**
  - Scaffolded the solution: 4 projects plus 2 test projects, central package management.
  - Wrote the domain model and its invariants, the EF Core schema and initial migration, Identity cookie authentication, antiforgery protection, per-request lookup of the employee's membership from the database, atomic employee provisioning, the development seed, and a minimal React login page.
- **Issues found and corrected during implementation:**
  - **Vulnerable dependencies.**
    - NuGet audit (warnings treated as errors) found vulnerable packages pulled in by the 10.0.10 Microsoft packages.
    - Claude upgraded to the 10.0.15 patch instead of suppressing the warnings.
    - Recorded in DECISIONS D6.
  - **Plain-HTTP cookie conflict.**
    - The first end-to-end HTTP check returned 500 on login: the antiforgery system rejects `SecurePolicy=Always` on plain-HTTP requests.
    - Claude resolved it with an explicit Development-only flag that the API refuses in any other environment. The production policy is unchanged and is exercised by the HTTPS-based integration tests.
    - Recorded in DECISIONS D3.
  - **Empty migration script.** The first migration script was empty: `--no-build` used a stale build. After a rebuild, Claude reviewed the generated SQL against the plan: composite FK, filtered unique index, check constraints, rowversion, `datetime2(7)`, and the unique normalized-email index.
- **Verification:** See the M1 checkpoint report: unit tests, Testcontainers integration tests, curl checks against the API, and a real Chrome session through the Vite proxy.
- **Architecture review feedback (M1 checkpoint):**
  - Move the SQL Server password and the connection string out of committed configuration.
  - Provide a `.env.example`.
  - Bind the SQL Server port to localhost.
- **Claude's contribution:**
  - Compose now reads `MSSQL_SA_PASSWORD` from a git-ignored `.env` and fails fast if it is unset.
  - The API reads its connection string from user-secrets or an environment variable.
  - A design-time `DbContext` factory with no credentials keeps the EF CLI working without secrets.
  - Port published as `127.0.0.1:14333`.
  - Re-verification on a fresh volume showed that `localhost` resolved to IPv6 `::1` and timed out (sqlcmd confirmed IPv4 works and IPv6 doesn't). The documented connection string now uses `127.0.0.1`.

## 7. M2 core backend (2026-12-04)

- **Claude's contribution:**
  - Wrote the TimeAPI.io client: strict validation, bounded retry and timeouts, no fallback.
  - Wrote the locked Clock In / Clock Out store, the attendance queries, employee administration, endpoints and the 503 mapping.
  - Added a fake time source in the test project only, plus unit, integration and live tests.
- **Issues found by the tests and corrected:**
  - **Timeout produced a 500.** A unit test showed that when every attempt timed out, Polly's `TimeoutRejectedException` escaped the client and the API would have returned 500 instead of 503. The client now catches it explicitly (DECISIONS D5).
  - **Untranslatable queries.** Integration tests showed 500s on the employee get, create and deactivate endpoints. `Where` and `OrderBy` were applied to a DTO built through its constructor, which EF Core cannot translate. The code now filters on the entity and projects last.
  - **Lock test that never contended.** Without coordination, the read-only pre-check would have rejected most parallel requests before they reached the lock. The parallel tests therefore hold every request at a barrier inside the fake provider call, so all 10 contend for the employee lock.
- **Verification:** see the M2 checkpoint report (unit, integration, repeated concurrency runs, live provider test, live end-to-end clock in and out via curl).

## 8. M3 frontend, review and final verification (2026-12-04/05)

- **Claude's contribution:**
  - Built the employee and administrator UI with no new runtime dependencies (D11).
  - Ran a code and security review, the browser verification and a clean-checkout verification.
  - Completed the README, DECISIONS (D11, D12, edge cases, limitations), the traceability table and CI.
- **Review findings, fixed with regression tests (D12):**
  - Malformed query values and JSON bodies, an extreme `to` date and an extreme `page` returned 500 instead of 400.
  - API responses had no `no-store` or security headers.
  - In a narrow race, login left a cookie behind after rejecting a just-deactivated user.
  - A double click within one frame could send two Clock In requests.
- **Issues in Claude's own process, corrected:**
  - A PowerShell 5.1 rewrite read UTF-8 files as ANSI and corrupted non-ASCII characters (`…` → `ג€¦`) in four new frontend files. Claude mapped each corrupted sequence back to the original character and verified that no corruption remains anywhere in the repository. Some earlier PowerShell edits had added UTF-8 BOMs to files; these are harmless and were left unchanged. Later file rewrites used Node or the editor instead.
  - The temporary display data for the browser checks took two attempts: `sqlcmd` defaults to `QUOTED_IDENTIFIER OFF`, which the filtered unique index rejects, and the first script applied `DATEADD` to a `date` value.
- **Verification results:**
  - **Browser (Chrome, local Development stack, real TimeAPI.io):**
    - employee login, Clock In and Clock Out with Zurich offsets
    - a conflict from "another tab" reconciled with a message
    - admin employee table; create with client-side and duplicate-email feedback
    - deactivation: 409 while the employee was clocked in, then success, and the deactivated user's login refused
    - company history with employee and date filters and pagination; overnight "+1 day" and DST offsets displayed correctly
    - the Fabrikam admin saw only Fabrikam data, and direct API calls with Contoso IDs returned 404
    - provider unreachable → "nothing was recorded" after a bounded 4.3 s, and no shift created
    - deactivated session → back to sign-in
    - phone-width layout; no console errors
    - Temporary rows used for the display checks (source `ui-check`) were inserted into the local dev database only, and deleted afterwards.
  - **Clean checkout:** a fresh copy of the files git would include (114 files, no build output or secrets), README steps only, on a new database volume. Result: migration and seed applied; SPA, proxy, login and Clock In/Out with real provider timestamps worked; 53 unit and 55 integration tests passed; the idempotent migration script was generated.
  - **CI workflow:** written, but not yet run on GitHub; it runs on the first push.
