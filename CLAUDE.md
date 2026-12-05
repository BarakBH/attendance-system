# CLAUDE.md

Multi-tenant SaaS attendance system. Companies manage their employees, and employees clock in and out. The first customer is in Zurich. The data will feed payroll later, but payroll calculation is out of scope.

The approved plan is at `.claude/plans/senior-backend-engineering-serene-snowglobe.md`. Revision 2 is authoritative. The M4 addendum is `.claude/plans/m4-production-excellence.md` (Revision 2 authoritative). Decisions are recorded in `DECISIONS.md` (D1–D18).

## Architecture boundaries

- `src/Attendance.Domain` has no dependencies. It holds entities, invariants and domain errors.
- `src/Attendance.Application` depends on Domain only. It holds the use-case services and the port interfaces. **No EF Core and no HTTP here.**
- `src/Attendance.Infrastructure` holds EF Core (SQL Server), the Identity stores, and the TimeAPI.io client.
- `src/Attendance.Api` holds the Minimal API endpoints, authentication and authorization, antiforgery, ProblemDetails mapping, and DI composition.
- `frontend/` is React + TypeScript (Vite). In development it calls the API through the Vite proxy (same origin).
- No MediatR, no generic repositories, no new infrastructure (Redis, queues and so on) without a recorded decision.

## Non-negotiable invariants

1. **Clock In and Clock Out timestamps come only from the external time API** (TimeAPI.io v1, Europe/Zurich). Never use the browser clock, `DateTime.UtcNow`, `TimeProvider.System`, the database clock or a cached value as an attendance timestamp, not even as a fallback. If the provider fails, return 503 and persist nothing. `BannedApiAnalyzers` (`src/BannedSymbols.txt`) enforces the clock ban in Domain and Application at compile time.
2. Get a fresh timestamp for each new mutation. Fetch it **before** opening the transaction. Never hold a transaction open across an HTTP call.
3. Lock the employee row first (`UPDLOCK, ROWLOCK`) in every attendance or deactivation transaction, and re-check all invariants inside that transaction.
4. At most one open shift per employee (filtered unique index). Clock Out targets an explicit shift ID. A closed shift is never modified, and `ClockOut >= ClockIn`. Clock In and Clock Out require an `Idempotency-Key`; the `AttendanceRequests` ledger row is written in the same locked transaction as the shift, only for committed successes, and a replay never writes or calls the provider (D1).
5. The tenant (company) comes from the authenticated user's database membership, never from client input. A cross-tenant access attempt returns 404.
6. Inactive employees cannot log in, cannot use old cookies, and cannot change attendance. Deactivation is blocked while the employee has an open shift. Nothing is hard-deleted.
7. Store instants as UTC (`datetime2`, read back as `DateTimeKind.Utc`). Serialize them with `Z`. Display them in Europe/Zurich with the offset. Compute durations from UTC instants.
8. The fake time source lives in the test projects only.

## Conventions

- .NET 10, nullable enabled, warnings treated as errors, file-scoped namespaces, `async` all the way down with `CancellationToken`.
- Endpoints return DTOs, never entities. Errors are returned as ProblemDetails with a `code` extension (for example `attendance.already_clocked_in`).
- Professional English everywhere. Conventional Commits.

## Commands

```bash
dotnet build Attendance.slnx
dotnet test Attendance.slnx --filter "Category!=LiveProvider"      # needs Docker (Testcontainers)
dotnet test tests/Attendance.UnitTests --filter "Category=LiveProvider" -- xUnit.Explicit=only   # explicit live smoke test (real TimeAPI.io)
dotnet test tests/Attendance.IntegrationTests --filter "Category=E2E" -- xUnit.Explicit=only     # explicit Playwright suite (needs frontend/dist)
dotnet test tests/Attendance.IntegrationTests --filter "Category=Load" -- xUnit.Explicit=only    # explicit bounded load test (docs/PERFORMANCE.md)
docker compose up --build                                           # reviewer stack: http://localhost:8080 (Development, local only)
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --wait sqlserver   # dev SQL on 127.0.0.1:14333
dotnet run --project src/Attendance.Api --launch-profile http       # dev API :5080 (migrates + seeds in Development)
cd frontend && npm ci && npm run dev                                # http://localhost:5173 (Vite proxy, hot reload)
cd frontend && npm run lint && npm run build                        # frontend checks (also run in CI)
bash scripts/container-smoke.sh <compose-project>                   # smoke test of a running stack (no provider calls)
dotnet ef migrations add <Name> -p src/Attendance.Infrastructure -s src/Attendance.Api
dotnet ef migrations script --idempotent -p src/Attendance.Infrastructure -s src/Attendance.Api -o migrate.sql
dotnet ef database update -p src/Attendance.Infrastructure -s src/Attendance.Api --connection "<explicit target>"
```

- The EF design-time factory has no connection string (D10): database-touching EF commands need `--connection`. Build first and never run EF commands with `--no-build` after a failed build (stale binaries).
- `docker compose down -v` permanently deletes the local database and Data Protection volumes. Never run it against the developer project without explicit approval; verify Docker changes in a separately named Compose project.

CI (`.github/workflows/ci.yml`) runs the backend build and tests, the frontend lint and build, the Playwright E2E suite and the Docker Compose container smoke test. Metrics (D15) use bounded tags only: never IDs, keys, emails or messages. In the frontend, keep runtime dependencies to `react` and `react-dom`, display the server's Zurich strings as-is, never compute totals in the browser (the summary is aggregated in SQL Server, D16), and never retry a mutation (D11). Payroll rules (breaks, overtime, rounding, day splitting) and attendance corrections are out of scope (D16, D18).

The local connection string lives in user-secrets (`ConnectionStrings:Attendance`) or the `ConnectionStrings__Attendance` environment variable. Never put it in a committed file.

## Security

- Never commit secrets. Use user-secrets or environment variables. Demo credentials are for Development only.
- Cookie: HttpOnly, Secure, SameSite=Strict, 8 h lifetime, no sliding expiration. Every mutation (including login and logout) requires an antiforgery token, and the SPA re-fetches it (`GET /api/auth/antiforgery`) after login and logout. No permissive CORS.
- Never log or return password hashes, tokens or unnecessary personal data. Never send employee data to the time provider.

## Git workflow and definition of done

- **Never commit or push without explicit human approval.** No destructive git commands and no history rewriting.
- Before proposing a commit:
  1. Review `git status` and the full diff.
  2. Check for secrets and generated artifacts.
  3. Run the build and the relevant tests, and report the exact results.
  4. Update the docs.
  5. Propose a commit message.
  6. Stop.
- Done means:
  - the acceptance criteria are met
  - the build passes
  - the relevant tests pass, or failures are disclosed
  - invariants and tenant isolation are verified
  - the docs are accurate
  - a human has reviewed the change
- Record real AI and human review events in `docs/AI_COLLABORATION.md`. Keep entries short and never invent any.
