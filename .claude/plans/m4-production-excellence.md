# M4 — Production Excellence · Revision 2 (for final architectural approval)

**Status:** Revision 1 (Appendix A) was approved in direction. This revision incorporates the architectural feedback.
- Baseline: green `main` at `58a1e34`.
- Revision 2 of the original plan stays authoritative for M0–M3.
- On approval, this file is copied to `.claude/plans/m4-production-excellence.md`, with both revisions included.

## 0. Why M4 exists (recorded as DECISIONS D13)

The product will feed salary calculations. M0–M3 are correct under normal use. M4 makes the product correct under realistic failures:
- retries and lost responses
- concurrent devices
- an unreliable provider
- operator blind spots

It also makes the product deliverable to a reviewer with one command. It adds no new infrastructure or business scope beyond a read-only attendance summary.

## 1. Decisions changed from Revision 1

| Topic | Revision 1 | Revision 2 | Reason |
|---|---|---|---|
| Idempotency storage | Key columns on `WorkShifts` | **`AttendanceRequests` ledger table** | The database enforces one identity per key across both operations (the developer's point; accepted) |
| Pre-check race | Unlocked lookup, then state pre-check | **Any early conflict is resolved under the employee lock before returning** | Closes the race you described (B misses the key, A commits, B returns 409) |
| Provider failure during a same-key race | 503 | **Final key lookup before returning 503** | A success already committed by another request is replayed |
| Frontend key lifetime | React ref | **`sessionStorage`, scoped to account + action + shift, plus a read-only lookup endpoint** | Survives a reload; reconciliation is based on evidence, not inferred from the status |
| Success-body parse failure | Treated as an ordinary error | **Treated as uncertain; the key is kept** | The transaction may already have committed |
| Login/logout transitions | Logout reconciliation only | **Also: login survives a failed token refresh; a blocking warning when sign-out is unconfirmed** | Your WP2 review |
| `Cache-Control: no-cache` | Add it | **Do not add it** (evidence in WP-A5) | Mixed evidence, marginal benefit |
| Docker | Not in scope | **M4B mandatory: one-command full stack** | New P0 |
| Attendance summary | Out of scope | **M4D, admin-only, server-side aggregate** | New P1 |
| Load evidence | — | **M4C, an explicit in-process test** | New P1 |
| E2E hosting | Test-only static-file `IStartupFilter` | **The production static hosting from M4B** | The E2E suite then also tests the real hosting path |
| Local-clock safeguard | — | **`BannedApiAnalyzers` in Domain and Application** | Cheap, compile-time |

## 2. Where I challenge the requested design (with evidence)

1. **One composite FK to the shift is enough for ownership.**
   - `(CompanyId, EmployeeId, ShiftId) → WorkShifts(CompanyId, EmployeeId, Id)` proves both that the shift belongs to that employee and that it belongs to that company.
   - The existing `FK_WorkShifts_Employees_CompanyId_EmployeeId` then proves that employee belongs to the company, transitively.
   - A second FK straight to `Employees` would be redundant. I recommend omitting it, and the ER diagram will show the chain. If you prefer it to be explicit, it costs no extra index, because the PK prefix covers it.
2. **No `CreatedAtUtc` on the ledger.**
   - It would be a server-clock value sitting next to attendance data, and no access pattern needs it. Retention is the shift's lifetime, and the time of the operation is already in the shift's provider timestamps.
   - A future purge job would add the column together with the job.
3. **Replay returns the current representation, not a snapshot.**
   - For Clock Out it is byte-equivalent in substance, because closed shifts are immutable. A Clock In replay may show a later clock-out.
   - This is documented explicitly, and we do not claim byte-identical replay.
   - A stored snapshot would add serialization and versioning for no correctness gain, because the client reconciles anyway.
4. **A small read-only endpoint `GET /api/attendance/me/requests/{key}`.**
   - Without it, the client can only learn whether an uncertain operation committed by re-sending the mutation. That risks turning an old intent into a new event, which is exactly what you want to prevent.
   - With it, reconciliation is evidence-based and never mutates anything.
5. **Docker reuses the existing `Development` environment** rather than adding a new `Demo` environment.
   - Every relaxation is already guarded by `IsDevelopment()`: insecure local cookies (with a startup refusal elsewhere), the seed, migrate-on-start and OpenAPI.
   - A new environment name would widen those guards and is a production foot-gun.
   - The container is loopback-only and clearly labelled as local.
6. **No SPA fallback route.**
   - The SPA uses hash navigation, so the server only ever needs `/` (`index.html`) and `/assets/*`.
   - Unknown paths, including `/api/anything`, therefore stay ordinary 404 ProblemDetails, which meets your "API errors must not return `index.html`" requirement by construction.
7. **The load evidence is an explicit in-process test (TestServer)**, not k6 or NBomber.
   - It exercises the real authentication, endpoints, use cases and SQL Server transactions, without a new tool.
   - The report states that it excludes Kestrel and the network, and that provider latency is simulated.

---

## 3. M4A — Core correctness (mandatory)

### WP-A1 · Authentication transitions (S)

**`api.ts`**
- `login()`: if the post-login antiforgery refresh fails, the login **still succeeds**. The token is set to `null`, so `request()` fetches a fresh token lazily before the next mutation (that behaviour already exists).
- `logout()` rethrows failures. The token is still refreshed in `finally`.

**`App.tsx` — `Shell.signOut`**
- On 204: clear the pending attendance operation, then show the login page.
- On any failure, reconcile with `GET /api/auth/me`:
  - 401 → the session is gone (this covers a successful logout whose response was lost) → login page.
  - 200 → a **blocking session panel** replaces the page content: "Sign-out could not be confirmed. Your session is still active on this device." It offers *Try sign-out again* (with a fresh token) and *Continue working*.
  - Network error → the same panel, with "could not reach the server".
- Attendance data is hidden while the panel is shown. No automatic retries.

**Documentation (D3 addendum)**
- Logout deletes this browser's cookie. There is no server-side session store, so a copied cookie remains valid until its 8-hour expiry.
- Deactivation is **immediate** through the per-request membership check, and the security stamp rotation is secondary.
- No centralised revocation of ordinary logouts is claimed.

**Tests:** Playwright (WP-C2):
- logout aborted before it reaches the server → panel shown; a reload is still signed in
- logout committed, then the response lost (`route.fetch()` + `route.abort()`) → login page; a reload is signed out
- antiforgery refresh after login aborted → signed in, and the first Clock In works

### WP-A2 · Tenant-safe audit references and tenant predicates (S)

- Two self-referencing composite FKs onto the existing `AK_Employees_CompanyId_Id`:
  - `FK_Employees_CreatedBy_SameCompany (CompanyId, CreatedByEmployeeId)`
  - `FK_Employees_DeactivatedBy_SameCompany (CompanyId, DeactivatedByEmployeeId)`
- Both `NO ACTION`. No cascade anywhere in the schema (verified in the snapshot).
- NULL audit values (seeded admins) are skipped by SQL Server's FK semantics.
- **Indexes:** EF adds one index per FK. That is acceptable, since each enables FK checks on delete of the referenced row, but I'll check that the generated migration contains only the 2 FKs and 2 indexes.
- **Migration `AuditForeignKeys`:**
  - `WITH CHECK`.
  - Existing data is valid: the seed is null, and API-created rows reference a same-company admin.
  - The docs will include a pre-check query for other databases.
- **Tenant predicates:** add `CompanyId` to the employee-only queries:
  - `AttendanceStore.cs:50` and `:55-57`
  - `EmployeeDirectory.cs:58` and `:100`
  - The queries in `AttendanceQueries` are already scoped.
- **Tests (raw SQL, 547):**
  - creator from another company
  - non-existent creator
  - deactivator from another company
  - deleting a referenced creator
  - NULL accepted
- Integration: create and deactivate through the API still work and store same-company references.

### WP-A3 · Durable attendance idempotency (L)

**Schema (migration `AttendanceRequests`)**

```
AttendanceRequests
  CompanyId   uniqueidentifier NOT NULL
  EmployeeId  uniqueidentifier NOT NULL
  RequestKey  uniqueidentifier NOT NULL
  Operation   tinyint          NOT NULL   CK_AttendanceRequests_Operation: IN (1 = ClockIn, 2 = ClockOut)
  ShiftId     uniqueidentifier NOT NULL
  PK_AttendanceRequests                    (CompanyId, EmployeeId, RequestKey)        -- the single request identity
  UX_AttendanceRequests_Shift_Operation    (CompanyId, EmployeeId, ShiftId, Operation) -- one request per attendance event
  FK_AttendanceRequests_WorkShifts_Owner   (CompanyId, EmployeeId, ShiftId) → WorkShifts(CompanyId, EmployeeId, Id)  NO ACTION
WorkShifts
  + AK_WorkShifts_Company_Employee_Id      (CompanyId, EmployeeId, Id)                -- FK target (new unique index)
```

- **Indexes, with their access patterns.** Exactly two:
  - The PK serves the key lookup.
  - The UX index enforces a real invariant (one Clock In record and at most one Clock Out record per shift) and doubles as the FK's child index.
  - The new WorkShifts AK is required as the FK target.
- The ledger is an Infrastructure entity (`AttendanceRequest`). The domain stays unchanged.
- Shifts created before the migration have no ledger rows. They stay readable, and they can be closed with a new key, which inserts a ClockOut row referencing the legacy shift.

**Contract**
- `Idempotency-Key` is **required** on both mutations.
  - Exactly one header value, `Guid.TryParseExact(value, "D")`, and not `Guid.Empty`. Otherwise 400 `request.idempotency_key_invalid`. That covers missing, malformed and multiple values.
  - Identity is `(membership.CompanyId, membership.EmployeeId, key)`, never taken from client input.
- **Replay** of a committed request:
  - 201 with `Location` (Clock In) or 200 (Clock Out), plus `Idempotent-Replayed: true`.
  - The body is the current representation of the shift (§2.3).
  - Nothing is written, and the provider is not called.
- **Incompatible reuse** (different operation, or a different target shift) → 422 `attendance.idempotency_key_reused`. This needs a new `ErrorKind.Unprocessable`.
- Authentication, active membership and policy checks run before the endpoint, so they also apply to replays. A deactivated employee gets 401.
- `GET /api/attendance/me/requests/{key}` → 200 `{ operation, shift }` or 404 `attendance.request_not_found`. Employee-scoped, read-only.
- **Persisted outcomes: only committed successes.**
  - Rejections (409/404/422), provider failures (503) and rolled-back writes persist nothing, so a key is never poisoned.
  - **Acknowledged residual:** a request that was rejected earlier and whose duplicate arrives much later (only possible through infrastructure-level replays, because the SPA reuses keys only after uncertain outcomes) executes as a new intent, still subject to every state invariant.
  - No exactly-once delivery is claimed. The guarantee is "**at most one attendance event per key**".

**Transaction flow** (Application service + Infrastructure store; no HTTP call inside any transaction)

```
1  ledger lookup (no lock)               hit → compatible ? replay : 422                      [no provider call]
2  state pre-check (no lock)             conflict → 2a
   2a ResolveUnderLock: BEGIN; lock employee (UPDLOCK, ROWLOCK); ledger lookup; END
      hit → replay/422 ; miss → return the conflict (409/404) — authoritative, nothing written
3  provider timestamp (outside any tx)   failure → final ledger lookup: hit → replay ; miss → 503
4  BEGIN; lock employee; ledger lookup   hit → ROLLBACK; replay/422 (fetched timestamp discarded)
   active check; open-shift / target / chronology checks (unchanged)   conflict → 409 (authoritative: key known absent)
   INSERT/UPDATE WorkShift + INSERT AttendanceRequest; SaveChanges (one batch); COMMIT
5  failure recovery: unique violation (PK, UX, open-shift index) or deadlock 1205
   → the transaction is already disposed (`await using` inside try) → ChangeTracker.Clear()
   → fresh ledger lookup: hit → replay ; miss → map the original error (409 / concurrent_modification)
```

**Why the race is closed:**
- Every ledger row is inserted while the employee lock is held.
- Step 2a takes that lock before answering a conflict, so any same-key request that has already committed is visible.
- Any same-key request that is still in flight has not committed yet. It will take the lock later and find its own state.
- (A lock-free re-read after observing the conflict would also be correct, because the shift and its ledger row commit atomically. I chose the lock because it is easier to verify and costs one short transaction, only on the conflict path.)

**Documented in-flight behaviour.** If request B's provider call fails while A (same key) is still before its commit, B returns 503. A may then commit, and a later retry with the key replays A. Concurrent *first* attempts may each call the provider. Only *replays of already committed* requests are guaranteed not to call it.

**Unchanged:** employee-first locking, chronology validation, the filtered open-shift index, `rowversion`, `ReadCommitted`, no retry after a deadlock.

**Tests.** The invariants asserted throughout are:
- row counts in `WorkShifts` and `AttendanceRequests`
- unchanged original `ClockInUtc` and `ClockOutUtc` values plus their provider values
- provider call counts (`FakeExternalTimeSource.Calls`)
- 201/200 versus replay headers

| Test | Proves |
|---|---|
| Parallel same-key Clock In (10, gated at the provider) | 1 shift, 1 ledger row, 1 recorded, 9 replays |
| Parallel same-key Clock Out (10) | 1 close, original `ClockOutUtc` preserved, 1 ledger row |
| Different keys in parallel | Today's invariants: 1 open shift; the others get 409, with no ledger rows for them |
| Same key raced across Clock In and Clock Out | Exactly one commits; the other gets 422; 1 ledger row |
| Replay between lookup and pre-check | Deterministic via a test `DbCommandInterceptor` that holds B on a query tagged `attendance.precheck` (`TagWith`, which is harmless in production) until A commits → B replays, not 409 |
| Lost response after commit | Retry → replay, `Calls` unchanged |
| Delayed Clock In replay after S1 and S2 have both closed | Returns S1; still 2 shifts |
| Delayed Clock Out replay while S2 is open | Returns closed S1; S2 untouched and still open |
| Replay while the provider is down (`FailWith`) | 201/200 replay, `Calls` = 0 |
| Provider failure, then the same key succeeds | 503 then 201; 1 shift |
| Reuse with a different shift / a different operation | 422; nothing written |
| Same UUID used by two employees and by two tenants | Independent events |
| Deactivated employee replays | 401 |
| Pre-migration shift (inserted without a ledger row) | Readable and closable with a new key |
| Lookup endpoint | 200 for own committed keys; 404 for unknown keys and other employees' keys |
| Raw SQL | duplicate identity → 2627; second ClockIn row for a shift → 2601; ledger → another employee's shift → 547; cross-tenant → 547; Operation 3 → 547; deleting a referenced shift → 547 |
| Atomicity | A test interceptor fails the `AttendanceRequests` INSERT → 0 new shifts, 0 ledger rows |
| Unit (fake store) | The service's decision table for steps 1–5, including the 2a race and the step-3 final lookup |

`ApiClient`: mutation helpers send a fresh key automatically, and there are explicit-key overloads, so existing tests keep their intent.

### WP-A4 · Frontend uncertain-operation lifecycle (M; same commit as A3, since the header becomes required)

The pending operation is stored as `sessionStorage["attendance.pendingOperation"]`, holding:

```
{ v:1, companyId, employeeId, action:'clock_in'|'clock_out', shiftId|null, key }
```

No passwords, tokens or timestamps are stored.

1. **Click.** The existing `inFlight` ref guard and disabled buttons stay.
   - If the stored pending operation matches this account, action and shift, **reuse its key**. Otherwise create `crypto.randomUUID()`.
   - Persist it **before** sending, because a reload during the request is the uncertain case.
2. **Outcome:**
   - 2xx with a readable body → clear it.
   - A definite failure (any response with a `code`: 409/422/404/400/503 `time.*`/`concurrent_modification`) → clear it.
   - **Uncertain** → keep it: status 0, 5xx without a `code`, a **2xx whose body cannot be parsed** (new `ApiError(status, …, 'response.unreadable')`), or any non-`ApiError` exception.
3. **Reconcile (read-only, automatic):** after an uncertain outcome, and on mount or reload when a pending operation exists for this account, call `GET /requests/{key}`:
   - 200 → show "Your Clock In at 08:10 was recorded" and clear the pending operation.
   - 404 → keep it and show "Not confirmed. Pressing Clock In again is safe and cannot record twice." The next press reuses the key.
   - Lookup error → keep it.
   - The status is refreshed as well, but it is never used as proof.
4. **Discard rules:**
   - A pending operation for a different company or employee is ignored and removed.
   - A user action that doesn't match (a different action or shift) gets a new key and replaces the pending one.
   - A confirmed sign-out clears it.
   - An old uncertain operation can only execute when the user presses the same action on the same shift, and after a 404 lookup it is not committed, so executing it is the user's current intent.
5. Mutations are never retried automatically (D11).

**Tests:** Playwright, a response lost **after** the server committed (`route.fetch()` then `route.abort()`):
- the page shows the uncertain state
- a reload triggers the lookup → "recorded"
- no duplicate shift
- the variant where the user presses again → replay header, still one shift

### WP-A5 · External time provider correctness (S)

- **Cache header: evidence and decision.**
  - The original investigation (`senior-backend-engineering-serene-snowglobe.md:68`) recorded 2 out of 2 requests with `Cache-Control: no-cache` returning 502 (cause unconfirmed).
  - Today's respectful probe was 10 requests, 2 s apart, interleaved: plain 4/5 × 200 and **1 × 502**; with `no-cache` 5/5 × 200.
  - Conclusion: the 502s are intermittent provider behaviour, and the header is neither proven harmful nor useful.
  - Rejecting the `Age` header detects responses that carry that header; it does not guarantee that every accepted response is uncached (a cache that omits `Age` is undetectable). **Decision: keep the known-working request and do not add the header.** Both observations will be recorded in D5.
- **Timeout documentation corrected (D5, README, comments):**
  - The per-attempt timeout (2 s) bounds each handler execution until the response headers arrive.
  - `ResponseContentRead` buffering of the body happens after the pipeline and is bounded only by the total timeout (5 s), which covers headers, body, parsing and validation.
  - **Retried:** network errors, attempt timeouts, 5xx, 408 and 429.
  - **Not retried:** other 4xx, a body stall or body read error, an oversized body (64 KB cap), an `Age` header, invalid payloads, and the total timeout.
  - The existing stalled-body test is pinned with `Calls == 1`.
- **Honesty:**
  - The provider offers no cryptographic or verifiable proof of freshness.
  - A stale value without an `Age` header cannot be detected.
  - Server-clock skew is logged for diagnostics only.
  - No SLA.
  - No fallback of any kind.
  - Deterministic substitutes exist only in the test projects. There is no runtime simulated-time mode.
- **Compile-time safeguard:** `Microsoft.CodeAnalysis.BannedApiAnalyzers` with `BannedSymbols.txt` in Domain and Application.
  - Banned: `DateTime.Now`, `DateTime.UtcNow`, `DateTime.Today`, `DateTimeOffset.Now`, `DateTimeOffset.UtcNow`, `TimeProvider.System`.
  - Not banned: `Guid.CreateVersion7()`.
  - Infrastructure legitimately uses an injected `TimeProvider` for audit and diagnostics only, so it is not banned there. A grep today shows no usages in Domain or Application.
  - It fails the build through warnings-as-errors.
- **Resource and handling review:**
  - responses are disposed
  - retries dispose intermediate responses (handled by Http.Resilience)
  - caller cancellation is propagated, not mapped
  - the oversized body is capped
  - No further demonstrated defect, so no refactoring.

**M4A acceptance**
- A replay of a committed request never writes and never calls the provider.
- 10 concurrent same-key requests produce exactly one event; concurrent first attempts may call the provider more than once.
- No early conflict is returned without authoritative key resolution under the lock.
- A provider failure never poisons a key.
- The race tests pass deterministically, 20 out of 20 local repetitions.
- Ledger identity and ownership are enforced by SQL Server, proven with raw SQL.
- A failed or unconfirmed sign-out never shows a signed-out state while the cookie is still accepted.
- Login survives a failed token refresh.
- Audit FKs are enforced, and all employee queries carry `CompanyId`.
- The docs match the actual timeout behaviour, and a test pins it.
- The build passes with the banned-API analyzer and 0 warnings; all tests pass.

---

## 4. M4B — One-command reviewer deployment (mandatory)

**`Dockerfile`** (multi-stage, repository root):
1. `node:22-alpine`: `npm ci`, then `npm run build` (from the lockfile).
2. `mcr.microsoft.com/dotnet/sdk:10.0`: copy `global.json`, `Directory.*.props`, `src/` → `dotnet publish src/Attendance.Api -c Release`.
   - **Spike:** check that the image's SDK is ≥ 10.0.300 (required by `global.json`). Otherwise pin the exact SDK tag.
3. `mcr.microsoft.com/dotnet/aspnet:10.0` (Debian, so ICU and tzdata are present; startup fails fast via `ZurichTime.Info` if tzdata were missing).
   - Copy the published output plus `dist` → `wwwroot`.
   - Create `/home/app/.aspnet/DataProtection-Keys` owned by the app user.
   - `USER $APP_UID` (non-root), port 8080.

**`.dockerignore`** excludes:
- `**/bin`, `**/obj`, `**/node_modules`, `frontend/dist`, `**/TestResults`
- `.env*`, `.git`, `.github`, `.claude`, `docs`, `tests`
- `**/*.user`, `**/secrets.json`

**API hosting (production code, small):**
- `UseDefaultFiles` + `UseStaticFiles` after the security-header middleware and **before** authentication, so assets cause no membership lookups.
- `index.html` gets `Cache-Control: no-cache`. Hashed `/assets/*` get `public, max-age=31536000, immutable`.
- No SPA fallback (§2.6). Without `wwwroot` (local development) nothing changes: Vite is still used.
- **Content-Security-Policy** for non-API responses: `default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'`.
  - It is verified in the browser console.
  - Fallback if anything breaks: ship without `style-src` tightening and document it.
- Tests:
  - `/` → HTML
  - `/api/nope` → 404 `application/problem+json`
  - asset cache headers
  - CSP present on `/` and absent on `/api`

**`docker-compose.yml` — full stack by default:**
- `sqlserver`:
  - **no published ports** (internal network only)
  - no `container_name`
  - the existing healthcheck
  - the named volume `attendance-sqldata` (same key, so the existing development volume is kept)
- `app`:
  - `build: .`
  - `ASPNETCORE_ENVIRONMENT=Development` (§2.5)
  - `ConnectionStrings__Attendance=Server=sqlserver,1433;…;Password=${MSSQL_SA_PASSWORD:-LocalDemoOnly_Passw0rd!}`
  - `127.0.0.1:8080:8080`
  - `depends_on: sqlserver: condition: service_healthy`
  - `restart: unless-stopped`
  - named volume `attendance-dpkeys` for Data Protection keys, so cookies survive container recreation
- **Credential tension, resolved:**
  - The password becomes `${MSSQL_SA_PASSWORD:-LocalDemoOnly_Passw0rd!}`.
  - It is labelled "local demo only, overridable through `.env`", and it guards a database that is unreachable from outside the Compose network.
  - `.env` becomes optional; an existing `.env` keeps working.
  - I'm rejecting an auto-generated credential: an extra init container and an entrypoint script would make it less reliable, with no security gain for an internal-only database.

**Developer workflow kept:**
- `docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d sqlserver` publishes SQL on `127.0.0.1:14333` for `dotnet run` and Vite hot reload.
- **One-time note:** removing `container_name` makes Compose recreate the development container under its project name. The volume, and so the data, is kept. I'll verify this on the real development setup without `-v`.

**Production statement (README):** the container setup is local and reviewer-only. Production requires:
- HTTPS and TLS termination
- the `Production` environment (no seed, explicit migrations, Secure cookies)
- a secret store
- a least-privilege SQL login instead of `sa`
- shared and protected Data Protection keys
- `ForwardedHeaders` behind a proxy

**CI `container-smoke` job:**
- `docker compose -p ci up -d --build`
- poll `/health/ready`
- check that `/` contains the root element
- antiforgery + demo login → 200
- `/api/nope` → 404 problem JSON
- `down -v`
- No provider call.

**Verification (from a fresh copy, isolated project `-p attendance-review`, fresh volume; the development database is untouched):**
- SQL healthy → API healthy → migration and seed logs
- the compiled SPA at `http://localhost:8080`
- login and logout
- Clock In/Out with real TimeAPI.io timestamps
- employee admin and company history
- tenant isolation
- `docker compose restart app` keeps the data
- `down` then `up` → data kept, still exactly 2 companies and 6 seeded accounts
- `exec app id` shows non-root
- the image has no `.env` or source
- `down -v` documented as **destructive**
- the isolated project is removed afterwards

**M4B acceptance:** all of the verification above passes on a fresh copy using only Docker. Existing development commands still work. The CI smoke job passes.

---

## 5. M4C — Verification and operational quality

### WP-C1 · Metrics (S)

- **`AttendanceMetrics`** (Api, `IMeterFactory`, meter `Attendance`):
  - Counter `attendance.mutations`.
  - Tags:
    - `operation` = `clock_in` | `clock_out`
    - `outcome` = `recorded` | `replayed` | `rejected` | `provider_failure` | `cancelled`
    - `error.type` = a stable error code from a bounded set (for example `attendance.already_clocked_in`, `attendance.concurrent_modification`, `request.idempotency_key_invalid`)
  - Answers: how many events are recorded, how often clients replay, and which conflicts dominate.
- **`TimeProviderMetrics`** (Infrastructure, meter `Attendance.TimeProvider`):
  - Histogram `attendance.time_provider.duration` (s), covering the whole operation including retries.
  - Tag `outcome` = `success` | `timeout` | `http_error` | `network_error` | `invalid_response` | `cancelled`.
  - Caller cancellation is recorded as `cancelled`, never as a failure.
  - Answers: is the provider degrading, and is it slow or failing?
- **No IDs, keys, emails or exception messages as tags.**
- Built-ins we rely on, documented: `http.client.request.duration` per attempt, and `http.server.request.duration`.
- Logs and traces stay as they are; replays are logged with IDs only.
- **Consumption:**
  - Locally: `dotnet-counters monitor -n Attendance.Api --counters Attendance,Attendance.TimeProvider`.
  - In production: the OpenTelemetry SDK plus an OTLP exporter. A documented snippet, not installed.
  - Alert examples: provider failure rate above 5 % over 5 minutes, provider p95 above 2 s, a spike in `concurrent_modification`, a sustained replay rate.
- **Tests:** `MetricCollector<T>` (test-only package) covers recorded, replayed, rejected, provider failure and cancelled.

### WP-C2 · Playwright smoke suite (M; spike first)

- **Setup:**
  - Microsoft.Playwright (.NET) in `tests/Attendance.IntegrationTests/EndToEnd`, `Category=E2E`, Explicit (the same pattern as LiveProvider).
  - The host: `ApiFactory` (Testcontainers SQL Server, `FakeExternalTimeSource` in test code only) on **Kestrel** (`UseKestrel`, .NET 10), serving the built SPA through the **M4B production static hosting** by setting the web root to `frontend/dist`.
  - Production authentication is unchanged.
- **Data and synchronisation:**
  - Each test provisions its own company and users through the existing `TestData` helpers.
  - Role- and label-based locators.
  - Synchronisation through `expect` auto-waiting and `WaitForResponseAsync`. No sleeps.
  - Traces only on failure, via `trace: retain-on-failure`. The demo password is the only credential in them.
- **Scenarios (6):**
  1. Employee: login → Clock In → shift start → Clock Out → history and duration.
  2. **Committed mutation with a lost response** → uncertain state → reload → lookup confirms → no duplicate; the press-again variant replays.
  3. Logout: failure → session panel; committed but response lost → signed out; success → a reload stays signed out.
  4. Admin: validation error, then create → the new user signs in → deactivation → that open session returns to login.
  5. Tenant isolation: the UI shows only the company's own data; a `fetch` with another tenant's IDs → 404.
  6. Provider failure (`FailWith`) → "nothing was recorded", 0 shifts → recovery on the next press.
- **CI `e2e` job:**
  - `npm ci && npm run build`
  - `pwsh playwright.ps1 install --with-deps chromium`
  - `dotnet test --filter Category=E2E -- xUnit.Explicit=only`
  - upload traces on failure
- **Fallbacks:**
  - If `UseKestrel` in WAF is unreliable: start the API from the M4B image with Testcontainers and the deterministic time substitute. Note that a container can't take an in-process fake; the substitute would then be a test-side HTTPS stub, which is heavier. **Decision rule:** if the WAF spike fails, I report it before choosing.
  - Secure cookies on `http://localhost` are accepted by Chromium. Fallback: an in-memory self-signed certificate with `IgnoreHTTPSErrors` in the test context only.

### WP-C3 · Bounded load verification (S–M)

- Explicit `Category=Load` test, in process (TestServer + Testcontainers SQL Server). The provider substitute has a fixed 50 ms simulated latency.
- **Independent scenario:**
  - 2 companies × 25 employees, concurrency 50 (one client per employee)
  - warm-up: 1 cycle each
  - measured: a fixed 1,000 cycles (2,000 mutations) with unique keys
- **Contention scenario:** for one employee, 20 parallel same-key requests and 20 parallel different-key requests, repeated over 25 rounds.
- **Recorded:**
  - concurrency
  - workload mix
  - throughput
  - p50 and p95 latency per operation
  - expected business conflicts versus unexpected errors (the target is 0)
  - post-run SQL invariants:
    - ≤ 1 open shift per employee
    - ledger rows = recorded successes
    - no request record whose shift belongs to another employee or tenant (guaranteed by the FK and asserted anyway)
    - unrelated employees' throughput is unaffected by the contention scenario
  - the environment: CPU, RAM, OS, Docker SQL Server
- **Output:** written to the test output and recorded once in `docs/PERFORMANCE.md`, with explicit limits: local machine, in-process host without Kestrel or network, simulated provider latency, **not a statement of production capacity**.

**M4C acceptance**
- Metrics are tested and low-cardinality.
- The 6 E2E scenarios pass in CI without the live provider; flakiness check: 5 consecutive local runs.
- The load report is reproducible with one command, shows 0 unexpected errors, and all invariants hold.

---

## 6. M4D — Product usefulness and delivery

### WP-D1 · Attendance summary, admin (M)

- **Endpoint:** `GET /api/attendance/summary?from&to&employeeId`. Admin only.
  - `from` and `to` are **required**, with a span of at most 366 days (bounded cost).
  - `employeeId` must belong to the company (404 otherwise, as today).
- **Semantics (D16):**
  - The same filter as history: the Zurich-local **clock-in date**.
  - A shift's **full** duration counts on its clock-in date. No clipping: clipping would split overnight and DST shifts across days and imply a payroll policy.
  - Worked time = the sum over **closed** shifts of the exact UTC difference. The SQL is `SUM(DATEDIFF_BIG(millisecond, ClockInUtc, ClockOutUtc))`, rounded down to seconds **once**.
  - Open shifts are counted separately and excluded from worked time.
  - Inactive employees are included.
  - Employees with no shifts in range are omitted.
- **Implementation:** one tenant-scoped, parameterised aggregate query (`SqlQuery<T>` with an explicit `CompanyId` predicate), using `IX_WorkShifts_Company_ClockIn`. The browser never sums anything.
- **UI:** a compact table above the company history (employee, closed shifts, open shifts, worked h:mm, plus a totals row), shown when both dates are set; otherwise a hint. The paginated history is unchanged.
- **Tests:**
  - tenant isolation
  - totals independent of the history page size
  - an open shift is excluded but counted
  - an overnight shift counted on its clock-in date
  - the DST fall-back shift = 3 h
  - empty → `[]` with zero totals
  - an inactive employee included
  - range validation
- **Out of scope:** an employee self-summary and CSV export.

### WP-D2 · Documentation, diagrams, screenshots, UI pass, demo script (M)

- **README, ordered for the reviewer:**
  1. product description, CI badge, technology stack
  2. **`docker compose up --build`**, the URL and demo credentials
  3. five-minute walkthrough
  4. screenshots
  5. verified guarantees
  6. links to the detailed sections
  7. Mermaid architecture diagram, Clock In and Clock Out sequence diagrams (replay and failure paths), ER diagram (tenant FKs and the ledger identity) — longer diagrams in `<details>`
  8. transaction boundaries and invariants
  9. test, E2E and load commands
  10. local versus production differences
  11. concise troubleshooting

  The development workflow moves to a "Development" section.
- **Screenshots** are captured from the real application (Docker stack, demo data) after implementation: sign-in, employee attendance, the uncertain/confirmed state, employee admin, company attendance with the summary.
- **UI pass, limited:**
  - spacing and typography consistency
  - table readability
  - focus-visible styles
  - labels for the icon-only elements
  - keyboard order
  - the new session panel and uncertain-operation banner
- **`docs/DEMO.md`:** a developer-oriented recording script covering the business flows, the lost-response replay, tenant isolation, provider failure and the one-command setup.
- **DECISIONS:**
  - D1 rewritten: idempotency delivered; the residual stated
  - D3 addendum: logout versus deactivation
  - D5 corrected
  - D13: M4 rationale
  - D14: audit FKs
  - D15: metrics
  - D16: summary semantics
  - D17: Docker reviewer delivery
  - **D18: future append-only correction workflow** — an `AttendanceExceptions` record (shift, proposed value, reason, requester, approver, state) that never overwrites provider timestamps; payroll would read an effective view. It is excluded because it requires business decisions on missing attendance, approval and payroll policy.
  - The known-limitations list updated.
- **Other documents:** REQUIREMENTS traceability, AI_COLLABORATION entry 9 (only real events), and CLAUDE.md:
  - invariant 4 gains the key requirement
  - Docker, E2E and load commands
  - the banned-API note
- **Wording:** "production-oriented guarantees", never "production-ready".

### WP-D3 · Final integration and security review

- A full diff review covering:
  - secrets
  - image contents
  - CSP
  - headers
  - cookie flags in the container
  - tenant predicates
  - the error paths of the ledger
  - logs (no PII)
- Final runs: all tests, E2E, load, LiveProvider, and the fresh-copy Docker verification.

**M4D acceptance:** summary semantics are tested and documented. The README is complete with real screenshots, and the diagrams match the code. The demo script is ready. The final review has no open findings.

---

## 7. Order, dependencies, effort

| Order | Package | Effort | Depends on |
|---|---|---|---|
| 1 | A1 auth | S | — |
| 2 | A2 audit FKs and predicates | S | — |
| 3 | A3 + A4 idempotency (one commit) | **L** | A2 (migration ordering) |
| 4 | A5 provider | S | — |
| — | **Checkpoint M4A** | | |
| 5 | B Docker and hosting | M | A3 migrations finished (the image includes them) |
| — | **Checkpoint M4B** | | |
| 6 | C1 metrics | S | A3 (the replay outcome) |
| 7 | C2 E2E | M | A1, A4, **B hosting** |
| 8 | C3 load | S–M | A3 |
| — | **Checkpoint M4C** | | |
| 9 | D1 summary | M | — |
| 10 | D2 docs, screenshots, UI, demo | M | everything (screenshots last) |
| 11 | D3 final review | S | everything |

**Commits.** Each builds and passes tests. Contract changes stay with their frontend.
1. `docs: introduce M4 production-excellence milestone` (plan copy and D13)
2. `fix(frontend): reconcile sign-in and sign-out transitions with the server` (A1)
3. `feat(db): tenant-safe audit foreign keys and consistent tenant predicates` (A2)
4. `feat(attendance): durable idempotency ledger for Clock In and Clock Out` (A3 + A4: API, migration, SPA, tests)
5. `fix(time): precise timeout guarantees and compile-time clock safeguard` (A5)
6. `feat(deploy): one-command Docker Compose reviewer stack` (B, CI smoke)
7. `feat(observability): attendance and time-provider metrics` (C1)
8. `test(e2e): deterministic Playwright smoke suite` (C2, CI job)
9. `test(load): bounded load verification and report` (C3)
10. `feat(reporting): admin attendance summary` (D1)
11. `docs: reviewer-oriented README, diagrams, screenshots, demo script and M4 records` (D2/D3, including the UI pass if it is small; otherwise a separate `style(frontend)` commit)

## 8. Risks and fallback decisions

| Risk | Fallback |
|---|---|
| The `sdk:10.0` image is older than 10.0.300 | Pin the exact SDK tag |
| WAF `UseKestrel` is fragile | Report it; the alternative is a container host with an HTTPS time stub on the test side (heavier, needs approval) |
| CSP breaks the SPA | Relax only the directive that breaks, and document it |
| Compose recreates the existing development container | The volume is kept; verify without `-v`; document the one-time recreation |
| The race test interceptor is brittle | Keep the unit-level decision-table test plus the parallel tests; report it |
| The E2E job's CI time (SQL image + browsers) | A separate job, with the npm and NuGet caches |
| Scope pressure | M4C and M4D items are dropped in reverse order (UI pass → load → E2E scenarios 5–6), and each drop is reported |

## 9. Recommended exclusions

- recording rejected or failed outcomes in the ledger
- response snapshots
- a purge job
- idempotency for the admin endpoints
- a server-side session store
- an employee self-summary or CSV export
- an OpenTelemetry exporter package or dashboards
- a correction workflow (design note only)
- an auto-generated database credential
- a new `Demo` environment
- an SPA fallback route
- `Cache-Control` on provider requests
- per-user rate limits
- payroll, Redis, queues, MediatR, multi-timezone support, a runtime simulated clock

## 10. Final verification

- `dotnet build` (0 warnings, banned-API analyzer active)
- `dotnet test Attendance.slnx`
- E2E, load and LiveProvider runs
- `npm run lint && npm run build`
- review the migration script for all three migrations
- the fresh-copy Docker verification (§4)
- a manual browser check of the lost-response replay on the Docker stack
- a secret and artifact scan
- a full diff review
- a checkpoint report with exact results after each group; **no commit or push without approval**

## 11. Approval clarifications (2026-12-05, binding during implementation)

1. **A 404 from the request lookup** proves only that no committed ledger record was visible at that moment. It does not prove an earlier request is no longer in flight. The frontend never executes an unresolved operation automatically and never silently treats a new intent as a retry: the pending banner offers an explicit *Retry Clock In (same request)* action and an explicit *Discard*. The normal action button always starts a new intent with a new key (and the server's state invariants still prevent a duplicate open shift or a second close).
2. **`Age` wording:** rejecting the header detects responses carrying it; it does not guarantee every accepted response is uncached. The freshness limitations stay documented.
3. **Logout tests** distinguish the server generating the cookie-deletion response from the browser receiving and applying it. A response lost before `Set-Cookie` reaches the browser can leave the session active; the tests assert the real browser session state (`/api/auth/me` from the page, and a reload).
4. **Load interference** is measured with unrelated-employee traffic running concurrently with the same-employee contention workload. Report measured results and limits, not scalability guarantees.
5. **Docker** must work from a fresh checkout with only Docker Compose and internet access: real external timestamps, persistent data, same-origin hosting, non-root runtime, migration and seed behaviour, loopback-only exposure; the existing development database is preserved.
6. **Summary** aggregates exact durations with sufficient precision, stays tenant-scoped, covers all matching records independently of pagination, and introduces no payroll policy.

---

# Appendix A — Revision 1 (superseded; preserved for history)


## Context — why this milestone exists

M0–M3 are complete, CI run #2 is green, and the developer has walked through both roles and checked tenant isolation. The assignment asks for a production SaaS product whose attendance data will later decide salaries. The remaining risk is no longer missing features. It is the gaps between "correct under normal use" and "correct under retries, failures and operations".

M4 closes the gaps a strict reviewer would find. No new business features, no new infrastructure, and the existing architecture boundaries stay as they are. The rationale will be recorded as **DECISIONS D13**, with a pointer from CLAUDE.md. Revision 2 stays authoritative for M0–M3; this plan is the M4 addendum.

## Review findings (evidence from the current source)

| # | Severity | Finding | Evidence |
|---|---|---|---|
| F1 | P0 | **Sign-out can lie.** Any logout failure (network error, 5xx, stale antiforgery token → 400) is swallowed and the login screen is shown, while the auth cookie may still be valid. Reloading the page signs the user straight back in, which is dangerous on a shared terminal. | `frontend/src/App.tsx:68` `await logout().catch(() => undefined)`, then an unconditional `onSignedOut()` |
| F2 | P0 | **No request idempotency.** A delayed Clock In replay after a clock-out opens a new shift, and a lost response cannot be replayed (the client only gets 409). | `AttendanceService.cs:16-31`; DECISIONS D1 "known limitation" |
| F3 | P0 | **Audit references have no foreign key at all,** not even a simple one. `CreatedByEmployeeId` and `DeactivatedByEmployeeId` could point to a non-existent employee or another tenant's employee. | `EmployeeConfiguration.cs` configures no relationship for either column |
| F4 | P1 | **The per-attempt timeout does not cover the response body.** `ResponseContentRead` buffers the body in `HttpClient` *after* the resilience handler has returned, so the 2 s attempt timeout only bounds the wait for headers. A body that stalls is bounded only by the 5 s total, and is never retried. The behaviour is safe, but D5 ("Each attempt has its own timeout") overstates it. | `TimeApiIoTimeSource.cs:38`, `TimeProviderRegistration.cs:51`, `DECISIONS.md:116` |
| F5 | P1 | Provider requests carry no `Cache-Control: no-cache`, so nothing asks intermediaries not to serve a stored response. (The `Age` check only detects caching after the fact.) | `TimeProviderRegistration.cs:23-31` |
| F6 | P1 | No metrics: provider failures, conflicts and replays are visible only in logs. | No `Meter` in `src/` |
| F7 | P1 | No automated browser tests: the UI and the authentication flows were verified manually only. | DECISIONS "Known limitations" |

Reviewed and found sound, with no change planned:
- employee-first locking and invariants re-checked inside the transaction
- tenant filters in every query
- validation strictness, error mapping and bounded worst case (≈4.3 s) of the provider client
- antiforgery coverage
- the per-request membership check

---

## WP1 (P0) — Durable idempotency for Clock In / Clock Out

### Recommended design: "the shift row is the idempotency record"

Add two nullable `uniqueidentifier` columns to `WorkShifts`, mapped as **EF shadow properties** so the domain entity stays unchanged:
- `ClockInRequestKey`: set by the INSERT that opens the shift
- `ClockOutRequestKey`: set by the UPDATE that closes it

Each column gets a filtered unique index:
- `UX_WorkShifts_Employee_ClockInKey`: `(EmployeeId, ClockInRequestKey) WHERE ClockInRequestKey IS NOT NULL`
- `UX_WorkShifts_Employee_ClockOutKey`: the same for `ClockOutRequestKey`

**Why this is the simplest correct design:**
- **Atomic by construction.** The key is written in the same row write as the attendance event, so they can never diverge.
- **No pending state.** A key is persisted only when its attendance event commits. A provider failure, deadlock or validation error persists nothing, so a key is **never poisoned** and no "in progress" record ever needs cleaning up.
- **Retention equals the attendance record's lifetime.** Nothing is ever hard-deleted, so a replay is recognised even months later, and no purge job is needed. Storage is 2 × 16 bytes per shift plus two sparse filtered indexes.

### API contract

- `Idempotency-Key: <UUID>` is **required** on `POST /api/attendance/me/clock-in` and `POST /api/attendance/me/shifts/{id}/clock-out`. Making it required means the guarantee applies to every client, not only the ones that opt in.
  - A missing, malformed or all-zero key returns 400 `request.idempotency_key_invalid`.
- **Scope:** the key is scoped per employee. The employee is resolved from the server-side membership, so the company is implied; the same UUID used by different employees never collides.
- **Replay** (same key, same operation, same target shift):
  - Returns the original status code (201 for Clock In with its `Location`, 200 for Clock Out) and the header `Idempotent-Replayed: true`.
  - The body is the **current** representation of that shift, re-read from the database. For Clock Out it is identical to the original, because closed shifts are immutable. For Clock In it may already show the later clock-out, which is the truthful state.
  - **No new event and no provider call.**
- **Incompatible reuse** returns 422 `attendance.idempotency_key_reused`, following the IETF Idempotency-Key draft. Examples:
  - a key used for Clock In sent to Clock Out
  - a Clock Out key sent with a different `shiftId`
  - This needs a new `ErrorKind.Unprocessable` mapped to 422 in `ApiProblems.ToProblem`.

### Flow (`AttendanceService` + `AttendanceStore`; no HTTP inside any transaction)

1. Read-only key lookup, no lock: `WHERE EmployeeId=@e AND (ClockInRequestKey=@k OR ClockOutRequestKey=@k)`.
   - Found and compatible → replay. Found but incompatible → 422.
   - **This must run before the existing open-shift pre-check.** Otherwise a replayed Clock In would hit its own open shift and return 409.
2. Existing pre-check, then a fresh provider timestamp (unchanged; still outside the transaction).
3. Transaction: lock the employee row (`UPDLOCK, ROWLOCK`) first, as today. **Re-run the key lookup under the lock** (authoritative), then the existing invariants, then write the shift together with its key, then commit.
   - If the key is now found, a concurrent request with the same key committed first: discard the fetched timestamp and replay. Nothing is written.
4. Backstop: a unique violation on either key index is treated as "committed concurrently". After rollback, re-run the lookup and replay.

### How each requested scenario is handled

| Scenario | Handling |
|---|---|
| Concurrent requests with the same key | Serialised by the employee lock: the first commits, the second replays (it may make one redundant provider call, which is acceptable). |
| Lost response, then retry with the same key | Replay without calling the provider. |
| Delayed Clock In replay after a clock-out and even a later shift | Replays the original (now closed) shift; no new shift. **This closes the D1 limitation.** |
| Clock Out bound to its shift | The target shift ID is part of the compatibility check. |
| Provider failure | Nothing stored, so retrying with the same key works normally. |

**Documented residual:** a key whose first attempt failed deterministically (for example, a 409) is not recorded, so a much later duplicate of that same request would execute as a new intent. The frontend issues a new key for each user action and reuses a key only after an **uncertain** outcome, so this needs infrastructure-level replays of a request that already failed. Recording failures would require writes on the rejection paths; I consider that disproportionate.

### Frontend (`api.ts`, `AttendancePage.tsx`)

- `clockIn(key)` and `clockOut(shiftId, key)` send the header. The key comes from `crypto.randomUUID()`, which is random (v4), not a timestamp.
- A ref holds `{ action, shiftId, key }` for the current logical operation:
  - New key on a fresh user action.
  - **Reuse** the key only when the previous attempt was uncertain (`ApiError.isUncertain`) and the user presses the same action for the same shift again.
  - Clear it on success or on a definite failure, and also when the reconciled status no longer matches the pending action.
- Still never retried automatically (D11). The "unknown result" message now says that pressing again is safe.

### Alternatives considered

- **(a) A separate `AttendanceRequests` table** (PK `(EmployeeId, Key)`, Operation, ShiftId, composite FKs).
  - Pros: the database itself enforces key uniqueness across both operations, and the table extends to other mutations.
  - Cons: a second table to keep atomic, plus its own FK and retention questions.
  - Under the employee lock the shift-column design gives the same guarantees with less code, so (a) is held in reserve in case idempotency is later needed for other mutations.
  - Accepted limitation of the column design: uniqueness of one key *across* the two columns is enforced by the locked re-check, not by a database constraint.
- **(b) Storing a snapshot of the response body.** This adds data that can be derived from the shift, so it was rejected.
- **(c) An optional header.** This leaves the duplicate window open for any client that omits it, so it was rejected.
- **(d) Redis or a distributed lock.** Out of scope and unnecessary.

### Tests

- **Integration, real SQL Server:**
  - replay without a provider call (`Time.Calls` unchanged)
  - replay after a lost response
  - delayed Clock In replay after clock-out and a second shift
  - Clock Out replay
  - key reuse across operations and across shifts (422)
  - missing or invalid key (400)
  - provider failure followed by a successful retry with the same key
  - **10 parallel requests with the same key** (gate via `FakeExternalTimeSource.BeforeReturn`) → exactly 1 shift, 1 created and 9 replays
  - parallel requests with different keys keep today's invariants
  - a raw-SQL test of the filtered unique indexes
- **Unit:** the compatibility rule.
- `ApiClient` gains an automatic per-call key, plus an explicit-key overload, so existing tests keep their intent.

---

## WP2 (P0) — Correct sign-out

- `logout()` no longer hides failures. In `Shell.signOut`:
  1. `POST /logout` returns 204 → anonymous, as before.
  2. On any failure → **reconcile** via `GET /api/auth/me`:
     - 401 → the session really is gone → anonymous.
     - 200 → stay signed in and show "Sign-out did not complete. You are still signed in. Please try again."
     - Network error → stay signed in and show "Could not confirm sign-out. Check your connection and try again."
  - The antiforgery token is refreshed in every case (existing behaviour).
- The backend is unchanged. Logout already clears the cookie, and an expired session reconciles to 401.
- **Regression tests (WP6, Playwright):**
  - abort `POST /api/auth/logout` with `page.route` → still signed in with the error message, and a reload stays signed in
  - normal sign-out → a reload stays signed out
  - This mocks the network on the test side only, with no production bypass.

## WP3 (P0) — Tenant-safe audit references

- In `EmployeeConfiguration`, add two **self-referencing composite FKs** onto the existing alternate key `AK_Employees_CompanyId_Id`:
  - `(CompanyId, CreatedByEmployeeId) → Employees(CompanyId, Id)` named `FK_Employees_CreatedBy_SameCompany`
  - `(CompanyId, DeactivatedByEmployeeId) → Employees(CompanyId, Id)` named `FK_Employees_DeactivatedBy_SameCompany`
  - Both `ON DELETE NO ACTION`, so an employee referenced in an audit column cannot be deleted. That is consistent with "nothing is hard-deleted".
- NULL audit values (seeded accounts) are not checked: SQL Server skips the FK when any column is NULL.
- **Migration `AuditForeignKeys`.**
  - Adds both FKs `WITH CHECK`, plus the supporting indexes EF creates by convention.
  - Existing data is consistent: the seed uses `null`, and API-created rows reference a same-company admin. If any non-local database contained inconsistent rows, the migration would fail safely; the docs will include a pre-check query.
- **Raw-SQL constraint tests (`DatabaseConstraintTests`):**
  - `CreatedBy` pointing to another company's admin → 547
  - `CreatedBy` pointing to a non-existent ID → 547
  - `DeactivatedBy` pointing across tenants → 547
  - deleting an employee referenced as creator → 547
  - NULL audit values accepted
- Risk: EF with an FK column shared between relationships (`CompanyId`). I'll verify that the generated migration SQL is exactly the two FKs and their indexes.

## WP4 (P1) — External time provider: precise guarantees

- **Correct the documentation (F4).** The attempt timeout bounds the time to response headers; the 5 s total bounds everything, including the body. A stalled body is not retried.
  - Pin this in the existing `Stalled_response_body_is_bounded_by_total_timeout` test by asserting `Handler.Calls == 1` and an elapsed time close to `TotalTimeout`.
  - I'm not changing the pipeline: moving body reads into the per-attempt scope adds complexity, and the worst case is already bounded.
- **Request header `Cache-Control: no-cache` (F5):** one line, with a unit test asserting it is sent.
- **Write down what cannot be guaranteed.**
  - The provider gives no signed or verifiable time.
  - A stale value without an `Age` header cannot be detected; skew against the server is logged for diagnostics only and never alters a timestamp.
  - There is no SLA.
  - No local fallback. Unchanged.

## WP5 (P1) — Lightweight metrics (built-in `System.Diagnostics.Metrics`)

- **`AttendanceMetrics`** (Api, `IMeterFactory`, meter `Attendance`):
  - Counter `attendance.clock.operations`.
  - Tags: `attendance.operation` = `clock_in` | `clock_out`; `attendance.outcome` = `recorded` | `replayed` | `rejected` | `unavailable`; `error.type` = the stable error code (a bounded set).
  - Recorded once per request in the two endpoints.
- **`TimeProviderMetrics`** (Infrastructure, meter `Attendance.TimeProvider`):
  - Histogram `attendance.time_provider.duration` in seconds, covering the whole operation including retries.
  - Tag `outcome` = `success` | `timeout` | `http_error` | `network_error` | `invalid_response`.
- **No tenant, employee, shift or email tags.** Per-attempt provider latency already comes from the built-in `http.client.request.duration`, and API latency from `http.server.request.duration`.
- **How the metrics would be consumed** (documented, not built):
  - Locally: `dotnet-counters monitor -n Attendance.Api --counters Attendance,Attendance.TimeProvider`.
  - In production: the OpenTelemetry SDK with an OTLP exporter to Prometheus/Grafana or Azure Monitor, which is one package and a few lines of configuration.
  - Example alerts:
    - provider failure rate above 5 % over 5 minutes
    - provider p95 duration above 2 s
    - a spike in `concurrent_modification`
    - a sustained replay rate, which signals network problems on the client side
- **Tests:** `MetricCollector<T>` (`Microsoft.Extensions.Diagnostics.Testing`, test-only) asserts outcomes for recorded, replayed, rejected and unavailable requests.

## WP6 (P1) — Deterministic Playwright smoke suite

- **Placement:** Microsoft.Playwright (.NET) tests in `tests/Attendance.IntegrationTests/EndToEnd/`, marked `Category=E2E` and Explicit, the same pattern as the LiveProvider test. A separate project would have to reference the xUnit v3 test executable, which is fragile.
- **Host:**
  - The existing `ApiFactory` setup (Testcontainers SQL Server + `FakeExternalTimeSource`, which lives in the test project only) started on **real Kestrel** (`WebApplicationFactory.UseKestrel`, .NET 10) on `localhost`.
  - The host serves the built `frontend/dist` same-origin through a test-only `IStartupFilter` (static files + `index.html` fallback).
  - Production authentication and timestamp handling are untouched, and the real provider is never called.
- **Five scenarios:**
  1. Employee: sign in → clock in → shift start shown in Zurich time → clock out → history row with duration → sign out → a reload stays signed out.
  2. Sign-out failure (WP2 regression): the logout request is aborted → still signed in, error shown.
  3. Admin: create-employee validation error, then success → the new employee can sign in → admin deactivates them → that employee's open session returns to sign-in.
  4. Tenant isolation: the Fabrikam admin sees only Fabrikam employees and shifts; a `fetch` from the page with a Contoso employee ID → 404.
  5. Provider failure: the fake returns `time.provider_unavailable` → "nothing was recorded" shown, no shift created; the next click succeeds.
- **CI:** a new `e2e` job:
  - `npm ci && npm run build`
  - `dotnet build`
  - `pwsh playwright.ps1 install --with-deps chromium`
  - `dotnet test --filter Category=E2E -- xUnit.Explicit=only`
  - upload a Playwright trace when a test fails
- **Risks I'll check first with a short spike:**
  - `UseKestrel` behaviour in WAF. Fallback: build the host manually with the same overrides.
  - Secure cookies over `http://localhost` (Chromium allows them). Fallback: an in-memory self-signed certificate with `IgnoreHTTPSErrors` in the test context only.

## WP7 (P1) — Reviewer experience (navigable, not longer)

README restructured top-down:
1. **CI badge** (`https://github.com/BarakBH/attendance-system/actions/workflows/ci.yml/badge.svg`) and a two-line summary.
2. **Production guarantees:** six crisp bullets — external-only timestamps, no fallback; at most one open shift and closed shifts immutable; idempotent Clock In/Out; tenant isolation, cross-tenant 404; immediate revocation; UTC storage with Zurich display.
3. **Five-minute reviewer walkthrough:** numbered steps with exact accounts and what to observe, including the idempotency and tenant-isolation checks.
4. **Screenshots:** 4 PNGs in `docs/images/`, captured from the local Development app with demo data only (sign-in, employee attendance, employee admin, company attendance).
5. **Architecture:**
   - Mermaid component diagram
   - Clock In and Clock Out **sequence diagrams**, showing the pre-check, key lookup, provider call outside the transaction, locked transaction and replay path
   - **ER diagram** with composite tenant FKs
   - The longer diagrams sit in collapsible `<details>` blocks.
6. The existing quick start, configuration, API (adds `Idempotency-Key`, 422, `Idempotent-Replayed`), tests (adds E2E), production readiness and troubleshooting sections, trimmed where they overlap.

Also:
- **DECISIONS:** D1 rewritten (idempotency delivered), D5 corrected, new D13 (M4 rationale), D14 (audit FKs), D15 (metrics); the known-limitations list updated.
- **REQUIREMENTS** traceability rows.
- **AI_COLLABORATION** entry 9.
- **CLAUDE.md:** invariant 4 gains "Clock In/Out require `Idempotency-Key`", plus the E2E command.

---

## Commit boundaries (each one builds and passes tests)

1. `docs: introduce M4 production-excellence milestone` (D13, CLAUDE.md plan pointer)
2. `fix(frontend): confirm sign-out with the server before leaving the session` (WP2)
3. `feat(db): enforce tenant-safe foreign keys for employee audit references` (WP3, migration and tests)
4. `feat(attendance): durable Idempotency-Key for Clock In and Clock Out` (WP1 backend, migration and tests)
5. `feat(frontend): send and safely reuse idempotency keys` (WP1 frontend)
6. `fix(time): send no-cache and document precise timeout guarantees` (WP4)
7. `feat(observability): add attendance and time-provider metrics` (WP5)
8. `test(e2e): add deterministic Playwright smoke suite and CI job` (WP6)
9. `docs: reviewer walkthrough, diagrams, screenshots and M4 records` (WP7)

## Scope boundaries

- **In scope:** exactly WP1–WP7.
- **Out of scope:**
  - payroll
  - correction workflow
  - idempotency for admin endpoints
  - an OpenTelemetry exporter package
  - dashboards
  - a purge job
  - password reset
  - per-user rate limits
  - CSP and hosting
  - Redis, queues or microservices
  - any change to the provider-only timestamp rule

## Acceptance criteria

- A replayed Clock In or Clock Out never creates or changes an attendance event and never calls the provider. 10 concurrent requests with the same key produce exactly one shift. A provider failure never blocks a later retry with the same key.
- A failed sign-out never shows the login screen while the server still accepts the cookie.
- Cross-tenant or dangling audit references are rejected by SQL Server (proven with raw SQL).
- The docs match the actual timeout behaviour, and a test pins it.
- The metrics carry no personal or high-cardinality labels, and tests assert them.
- The E2E suite runs in CI without the live provider and covers both roles, sign-out, tenant isolation and provider failure.
- Build has 0 warnings; all unit, integration and E2E tests pass; frontend lint and build pass; the live provider smoke test passes.

## Verification

- `dotnet build` (0 warnings)
- `dotnet test Attendance.slnx`
- E2E run (`--filter Category=E2E -- xUnit.Explicit=only`)
- LiveProvider smoke test
- `npm run lint && npm run build`
- Review `dotnet ef migrations script` output for both migrations
- Manual browser check on the dev database: Clock In with the response blocked in DevTools, then press again → replay, no duplicate
- Secret and artifact scan
- Full diff review, then report and stop for commit approval

Estimated effort: WP1 is the largest. WP6 carries the main technical risk (the spike comes first).
