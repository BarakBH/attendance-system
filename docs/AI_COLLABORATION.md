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
