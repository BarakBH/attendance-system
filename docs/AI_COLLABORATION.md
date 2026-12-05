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

## 9. M4A core correctness (2026-12-05)

- **Human review of the plan:** the developer rejected Revision 1 of the M4 plan and requested a full Revision 2. Changes requested included: a separate ledger table instead of key columns on `WorkShifts`; closing the race where a request misses the key and then reports 409 for a same-key request that committed meanwhile; `sessionStorage` for the operation key; auth transition fixes; and testing the `Cache-Control` header before adding it. The developer approved Revision 2 with six binding clarifications (plan §11), for example that a 404 from the lookup does not prove a request is no longer in flight.
- **Claude's contribution:** implemented M4A: auth transitions, tenant-safe audit FKs and predicates, the idempotency ledger with its lookup endpoint, the frontend uncertain-operation lifecycle, provider documentation corrections, and the banned-API analyzer, together with the tests listed in `docs/REQUIREMENTS.md`.
- **Issues in Claude's own process, corrected:**
  - The first `AuditForeignKeys` migration also contained the ledger's alternate key on `WorkShifts`, because the ledger configuration was already registered when that migration was generated. Claude removed the migration and regenerated it with the ledger configuration temporarily excluded, so each migration contains only its own changes. The temporary exclusion was then removed.
  - The first analyzer probe only showed the Domain error, because the Domain build failed first. A second, Application-only probe confirmed the analyzer fires in both projects.
- **Evidence that the race fix is tested:** with the lock-based conflict resolution temporarily disabled, the lookup/pre-check race test failed (409 instead of a replay). It passed again once the code was restored.
- **Provider probe:** 10 requests, 2 s apart. Without `Cache-Control: no-cache`: 4 × 200 and 1 × 502. With it: 5 × 200. The header was not added (D5).
- **Verification results:** build 0 warnings; 66 unit and 88 integration tests passed; race and concurrency tests passed 20 out of 20 repeated runs; the LiveProvider smoke test passed against the real TimeAPI.io; the M4A migration SQL was reviewed; frontend lint and build passed.
- **Human review of the verification:** the developer approved the backend evidence and required a migration pre-check and a manual browser verification on the existing development database before any commit.
- **Development database migration:** the D14 pre-check found 0 invalid creator and 0 invalid deactivator references. The API applied both migrations on startup without a reset (2 companies, 8 employees and 10 shifts kept), and all three new foreign keys are trusted (checked against existing rows).
  - **Claude's mistake, disclosed:** the first attempt used `dotnet ef database update`. Because the project has a design-time factory, that command ignored user-secrets and created an empty, schema-only `Attendance_DesignTime` database on a local Windows SQL Server instance instead. The development database was not affected; that stray database was left in place for the developer to decide on.
- **Browser verification (Chrome, local stack, real TimeAPI.io):**
  - Employee login, Clock In and Clock Out with Zurich offsets, and history (including the shifts from before the migration).
  - Every mutation carried a fresh UUID `Idempotency-Key`. A missing, malformed or all-zero key returned 400 `request.idempotency_key_invalid`.
  - Lost responses were simulated in the page after the server committed. The page sent only the read-only lookup, with no second POST, and reported the action as recorded.
  - With the lookup also unreachable, the pending banner appeared and the stored identity survived a reload. On reload the read-only lookup confirmed the commit, with 0 POSTs.
  - The explicit same-key retry returned `Idempotent-Replayed: true`. A planted, never-sent key produced the 404 "no record yet" banner, and nothing was sent until the user chose to retry.
  - The database showed exactly 3 new shifts, each with one Clock In and one Clock Out ledger row.
  - A logout that never reached the server showed the blocking session panel, with attendance hidden and `/api/auth/me` still returning 200. A logout processed by the server whose response the app saw as failed reconciled to the login page. Reloads after sign-out stayed signed out.
  - Admin: created an employee and deactivated them, with same-company audit references stored. Company history showed all 13 shifts, including those of deactivated employees.
  - API log: no errors, no personal data; two provider 502s were absorbed by the retry. Console: one Vite dev-server HMR error after a reload triggered from a script; a normal navigation rendered correctly.
  - **Found and fixed:** the transient "Checking with the server…" notice stayed visible under the pending banner after the check finished. It is now cleared; re-verified in the browser.

## 10. M4B one-command reviewer deployment (2026-12-05)

- **Human review:** the developer approved M4A and the commit separation, made the one-command reviewer deployment mandatory, and reported a concrete M4A finding: the EF design-time factory could silently target an unrelated local SQL Server. The developer asked for a safe design-time configuration, forbade dropping the stray `Attendance_DesignTime` database or touching other databases, and required verification from a fresh exported copy in a separate Compose project with isolated volumes.
- **Claude's contribution:** multi-stage `Dockerfile` and `.dockerignore`; same-origin static hosting with CSP and cache policy (`StaticHosting.cs`, `StaticHostingTests`); Compose rewrite (internal-only SQL Server, loopback-only app, health checks, `service_healthy` ordering, persistent database and Data Protection volumes, overridable local-only credential) plus `docker-compose.dev.yml`; the design-time factory without a connection string; `scripts/container-smoke.sh` and the CI job; documentation (README, D3/D10/D17, CLAUDE.md).
- **Claude's mistakes, disclosed:**
  - While changing the factory, a build failed (missing `using`). Claude then ran `dotnet ef database update --no-build`, which executed the **old** binaries: the old factory connected to `Attendance_DesignTime` once more. EF reported "No migrations were applied. The database is already up to date", so nothing changed there. Rule adopted and recorded in CLAUDE.md: EF commands only after a confirmed successful build, never `--no-build` after a failure.
  - `dotnet ef migrations remove` builds before deleting files, so during the probe of `--connection` a stale build applied an empty probe migration to the **disposable** test container. That container was removed; after a rebuild `migrations list` shows only the three real migrations.
  - The first smoke-script port check used `docker compose port`, which prints `:0` for an unpublished port and failed falsely. It now uses `docker port <container>`; a negative check against the dev container (`127.0.0.1:14333`) confirmed it detects a published port.
- **Verification evidence:**
  - Design time: without `--connection`, `database update` exits 1 with the explanatory message; `migrations add`, `remove --force`, `script --idempotent` and `has-pending-model-changes` work; `--connection` against a disposable container applied all migrations. The local SQL Server instance still holds only its previous databases, unchanged.
  - Reviewer stack (fresh `git archive` export, project `attendance-review`, no `.env`): `docker compose up --build` healthy in 41 s; uncached rebuild 16 s (base images already pulled); migrations applied and 2 companies with 6 accounts seeded; smoke script passed.
  - Browser (Chrome, `http://localhost:8080`, real TimeAPI.io): employee login by typing, Clock In and Clock Out with `timeSource: timeapi.io`; lost response reconciled by one read-only lookup; same-key replay `Idempotent-Replayed: true`; cross-operation reuse 422; admin create and deactivate; company history; Fabrikam admin saw only Fabrikam data and four cross-tenant requests returned 404; unconfirmed logout showed the blocking panel; normal logout and reload stayed signed out; no console messages under the CSP.
  - Persistence: `docker compose restart app` and a full `down`/`up` without `-v` kept all data (2 companies, 7 employees, 2 shifts, 4 ledger rows), logged "Demo seed skipped", and kept the existing sign-in valid (persisted Data Protection keys).
  - Inspection: process uid 1654; only port 8080 exposed; image about 129 MB with no source, tests, `.env`, certificates or secrets in layers, environment or history; cookies `HttpOnly; SameSite=Strict` without `Secure` (Development over HTTP, D3); SQL Server port unpublished.
  - Development workflow: after a `COPY_ONLY` backup, the documented dev command recreated the dev container under the project name on the same volume with identical row counts (2 companies, 9 employees, 14 shifts, 8 ledger rows) on `127.0.0.1:14333`; `dotnet run`, the Vite proxy and demo login still worked.
  - Tests: build 0 warnings; 66 unit and 94 integration tests passed.


## 11. M4C verification and operational quality (2026-12-05)

- **Human direction:** the developer approved M4B, asked for C1 (metrics), C2 (Playwright, after a short Kestrel spike) and C3 (bounded load test) in sequence, and asked for a report instead of a complicated workaround if the spike hit a blocker. No live provider in load tests; no fabricated measurements.
- **Claude's contribution:** `AttendanceMetrics` (endpoint-level counter, one measurement per request) and `TimeProviderMetrics` (histogram per complete provider operation) with tests; an HTTPS Kestrel browser host reusing `ApiFactory` and the production static hosting; seven Playwright tests for the six approved scenarios and a CI job; the bounded load test and `docs/PERFORMANCE.md`; D15 and documentation updates. Two test-only packages were added (`Microsoft.Extensions.Diagnostics.Testing`, `Microsoft.Playwright`).
- **Spike result:** `WebApplicationFactory.UseKestrel` with an in-memory self-signed loopback certificate worked on the first attempt. Production cookie policy (Secure) and static hosting were exercised over HTTPS, so no fallback was needed.
- **Issue found in Claude's own test, corrected:** the first lost-logout test used Playwright's `route.fetch()` and then aborted the response. The page showed the login screen, which looked like a product bug. The cause was that `route.fetch()` shares the browser context's cookie jar, so the cookie deletion was applied even though the page never received the response. The test now forwards the browser's exact request out of band and discards the response. It asserts that the server generated the deletion, that the browser still holds a valid cookie, and that the blocking panel appears. That matches D3 (no server-side session store). A second issue was a race: an assertion read a value set in the route handler before the handler had finished; it now waits for the panel first. No product code changed as a result.
- **No product bugs were found** by the new metric, browser or load tests.
- **Verification evidence:**
  - Default run: build 0 warnings; 74 unit and 97 integration tests passed (previous baseline 66 and 94; the new ones are the metric tests).
  - Browser suite: 7 of 7 passed, then 5 consecutive runs of 7 of 7 each (5 s per run after the shared host started). A deliberately failing probe test confirmed that a trace is written only on failure; the probe was then removed.
  - Load test: three consecutive runs, each with 0 unexpected errors, 25 of 25 contended bursts with exactly one recorded Clock In and one recorded Clock Out, 0 timestamp changes after replays, and all SQL invariants holding. Independent throughput was 500 to 567 mutations/s with and without contention (details and limitations in `docs/PERFORMANCE.md`).
  - The new CI job `e2e` first ran on GitHub after the push (run #5, passed); see the CI note below.
- **Developer approval:** the developer reviewed the checkpoint, approved the four commits and the push, and confirmed M4C as complete after run #6 passed.
- **CI failure after the M4C push, and its correction:**
  - **Observed:** GitHub run #5 (commit `f761734`) passed the new Linux Playwright job and the Docker Compose smoke job but failed the "Test" step of the backend job. The job log was not accessible from this environment (no authenticated GitHub CLI), and the same Release command passed locally on Windows.
  - **Inferred cause (not confirmed by the CI log):** a local check showed that the default test run still initialised the E2E collection fixture, visible as an extra SQL Server container, because xUnit creates collection fixtures even when all of the collection's tests are explicit and not run. On the backend runner that fixture would also install and launch Chromium without its system dependencies.
  - **Correction (`b114864`):** the browser host now starts lazily on the first E2E test that actually runs. Verified locally before pushing: no extra container in the default run; 74 unit, 97 integration and 7 of 7 E2E tests passed.
  - **Result:** run #6 on `b114864` passed all four jobs (backend build and tests, frontend lint and build, Playwright, Docker Compose smoke). This is consistent with the inferred cause but does not prove it.

## 12. M4D summary, final documentation and verification (2026-12-05)

- **Human direction:** the developer asked for the approved admin summary (server-side, tenant-scoped, exact UTC durations, Zurich clock-in dates, open shifts counted separately, inactive employees included, no payroll rules), a reviewer-oriented README with real screenshots and Mermaid diagrams, D16 and the remaining decisions, and full final verification, with no commit or push before approval. Mid-milestone the developer corrected the demo scope: the submission video must be about 2 minutes (3 at most), with any longer walkthrough kept separate.
- **Claude's contribution:**
  - `GET /api/attendance/summary` with `SummaryQuery` validation (both dates, at most 366 days), one parameterised aggregate (`DATEDIFF_BIG` in microseconds, rounded down to seconds once), the summary table on the Company attendance page, and 13 integration tests.
  - D16 (summary semantics) and D18 (design note for append-only corrections).
  - The restructured README and the Mermaid architecture, ER and sequence diagrams, checked against the EF configuration.
  - `docs/DEMO.md` (2-minute video script) and `docs/WALKTHROUGH.md` (optional, longer), plus updates to REQUIREMENTS (AC12, corrected scope list) and CLAUDE.md.
- **Corrections during the work:**
  - **Rounding expectation in Claude's own precision test.** The test first expected 3600 s for 1.2 s + 3599.999999 s; the correct single rounding of 3601.199999 s is 3601 s. The test was split into per-day and combined assertions; the implementation was unchanged.
  - **Overlong demo script.** Claude's first DEMO.md was a 12-minute walkthrough. After the developer's correction it became a 2-minute script, and the long version moved to WALKTHROUGH.md. A DevTools step that claimed to show a committed request with a lost response was also rewritten: request blocking stops the request before it reaches the server, so that case is shown through the E2E tests instead.
  - **Stale scope statement.** REQUIREMENTS still listed idempotency, the containerised frontend and browser tests as deferred, although M4 delivered them. Corrected.
- **Screenshots.**
  - Captured from a separately named Compose project (fresh volumes, port 8081) through real UI actions, with real TimeAPI.io timestamps and a 1280 px viewport. Only that project was removed afterwards; the development database and the reviewer stack were not touched.
  - **Real provider behaviour observed:** in the first capture run, TimeAPI.io returned 502 on both attempts of one Clock Out. The API answered 503 and recorded nothing, as designed. The throw-away stack was recreated, and the script now handles a 503 the way a user would (wait, then press again as a new action). In the second run one Clock Out again failed with 503 after two 502s and succeeded when pressed again; one other 502 was absorbed by the client's single retry.
  - **Automation timing observation, not changed:** a value typed into the date filter within about 60 ms of the page mounting was cleared, while values entered 300 ms or later were kept, including across 2 s delayed data loads. A person cannot pick a date that fast, so no code was changed; the capture script waits for the page to load first.
- **Verification evidence:** build with 0 warnings; 74 unit and 110 integration tests passed (13 new); 7 of 7 E2E tests passed against the new SPA build; the live TimeAPI.io smoke test passed; frontend lint and build passed; a fresh image built from the working tree passed `scripts/container-smoke.sh`, and the summary was exercised in that container through the UI.

## 13. Independent source-code review of `862984c` and corrections (2026-12-05)

- **Review:** an independent source-code review of the final repository at `862984c` accepted the architecture and the main attendance write path. It reported four findings, which the developer passed on with instructions to fix only those, without new features, dependencies or unrelated changes. The findings came from that review, not from Claude.
- **1. Summary precision (code defect in Claude's M4D implementation).** `DATEDIFF_BIG(microsecond, ClockInUtc, ClockOutUtc)` counts microsecond boundaries, so 08:00:00.0000001 → 08:00:01.0000000 (0.9999999 s) was reported as 1 s. Claude replaced it with exact 100 ns tick arithmetic: whole days from an exact date difference, plus the difference of the time-of-day ticks, each computed against its own midnight. This stays bounded without overflow for any `datetime2` interval, and the sum is still rounded down only once (D16).
  - A new regression test (0.9999999 s = 0 s, also across UTC midnight; 10 × 0.9999999 s = 9 s; 12 shifts = 11 s) **failed against the committed query** (expected 0, actual 1) and passes with the fix.
  - Claude's first version of the fix returned 500: the ticks-per-day literal is `numeric(12,0)` in SQL Server, which turned the sum into `decimal`. This was confirmed with `SQL_VARIANT_PROPERTY` and fixed by casting the literal to `bigint`.
- **2. Stale summary display.** `useLoad` kept the previous result while a new request was in flight, and no caller checked `refreshing`. A new date heading could therefore appear above totals for the old range. Claude found the same issue in the company history, the employee history and the employee list, and changed `useLoad` itself: when the inputs change, the state is `loading`; a refresh with unchanged inputs still keeps the current data.
  - Verified in Chromium with the summary and history responses delayed by 2 s. The committed frontend (reviewer stack) showed the new heading over 1 stale summary row and 2 stale history rows. The corrected build (a throw-away Compose project on port 8081) showed the loading messages and 0 stale rows, then the empty-period result.
- **3. DEMO.md preparation conflicted with the running reviewer stack** (both on port 8080). It now uses the running stack, or a separately named project on port 8081 through a Compose `!override` file kept outside the repository; `down -v` is only ever scoped to that project. Claude applied the same correction to WALKTHROUGH.md, which had the same instruction.
- **4. PERFORMANCE.md overstated a result.** The introduction now says that no measurable degradation of unrelated employees was observed under the tested workload on one machine, not that contention does not slow them down in general.
- **Verification evidence:** build with 0 warnings; 74 unit and 111 integration tests passed; 7 of 7 E2E tests passed; frontend lint (0 warnings) and build passed. A fresh image built from the working tree passed `scripts/container-smoke.sh`, and one real TimeAPI.io shift there (2,223,920 ticks) reported 0 s in both the summary and the history. The throw-away project was then removed; the development and reviewer data were not touched.
- **Developer checkpoint:** the corrections are uncommitted pending the developer's approval.

