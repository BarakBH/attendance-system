# Attendance Management System

A multi-tenant SaaS attendance system. Companies manage their employees, and employees clock in and out. Every attendance timestamp comes from an external Europe/Zurich time API.

> **Status:** work in progress (milestone M1, walking skeleton). The full README is written in milestone M3. Architecture and decisions are in [DECISIONS.md](DECISIONS.md), and requirements are in [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md).

## Prerequisites

- .NET SDK 10.0.300 or later (see `global.json`)
- Node.js 22+ and npm
- Docker Desktop (local SQL Server and integration tests)

## Quick start (development)

### 1. Start SQL Server (local container, bound to 127.0.0.1:14333)

```bash
cp .env.example .env          # then optionally replace the placeholder password in .env
docker compose up -d sqlserver
```

### 2. Configure the API connection string

The connection string is not committed. Store it in .NET user-secrets, which live outside the repository. Use the same password as in `.env`. Use `127.0.0.1`, not `localhost`: the port is published on IPv4 loopback only, and `localhost` may resolve to IPv6 `::1`.

```bash
dotnet user-secrets set "ConnectionStrings:Attendance" "Server=127.0.0.1,14333;Database=Attendance;User Id=sa;Password=ChangeMe_LocalDev_123!;TrustServerCertificate=True;Encrypt=True" --project src/Attendance.Api
```

Alternatively, set the environment variable `ConnectionStrings__Attendance` to the same value.

### 3. Run the API and the frontend

```bash
# API on http://localhost:5080. In Development it applies migrations and seeds demo data.
dotnet run --project src/Attendance.Api --launch-profile http

# Frontend on http://localhost:5173 (proxies /api to the API)
cd frontend
npm install
npm run dev
```

## Demo accounts (Development seed only)

These credentials are intentionally public. They exist only when the API runs in the `Development` environment with `Seed:Enabled=true`. Every demo account uses the password `Demo-Passw0rd`, which is set in `src/Attendance.Api/appsettings.Development.json`.

| Company | Administrator | Employees |
|---|---|---|
| Contoso Zurich AG | `admin@contoso.test` | `anna.meier@contoso.test`, `luca.weber@contoso.test` |
| Fabrikam Basel AG | `admin@fabrikam.test` | `sofia.brunner@fabrikam.test`, `noah.frei@fabrikam.test` |

## API overview

All mutations require the auth cookie and the `X-XSRF-TOKEN` header (token from `GET /api/auth/antiforgery`). Errors are ProblemDetails with a `code` extension.

| Endpoint | Who | Notes |
|---|---|---|
| `GET /api/attendance/me/current` | employee | `ClockedIn` / `ClockedOut` with the open shift |
| `POST /api/attendance/me/clock-in` | employee | No body. Timestamp comes from TimeAPI.io (Europe/Zurich). 201, 409 if already clocked in, 503 if the provider fails (nothing persisted) |
| `POST /api/attendance/me/shifts/{id}/clock-out` | employee | No body. 200, 404 for a shift that isn't yours, 409 if already closed, 503 on provider failure |
| `GET /api/attendance/me/shifts?from&to&page&pageSize` | employee | `from`/`to` are Zurich dates applied to the clock-in instant |
| `GET /api/attendance/shifts?employeeId&from&to&page&pageSize` | admin | Company-wide history |
| `GET /api/employees?includeInactive&page&pageSize`, `GET /api/employees/{id}` | admin | Own company only; other companies return 404 |
| `POST /api/employees` | admin | `{firstName, lastName, email, initialPassword}`, always creates a regular employee |
| `POST /api/employees/{id}/deactivate` | admin | Soft deactivation; 409 while a shift is open or when targeting yourself |

Shift times are returned as UTC (`...Z`) and as Europe/Zurich with the offset (`...+01:00` / `+02:00`). Durations are computed from UTC.

## Tests

```bash
dotnet test Attendance.slnx    # unit + integration tests; Testcontainers starts its own SQL Server (Docker required, no .env needed)
dotnet test tests/Attendance.UnitTests --filter "Category=LiveProvider" -- xUnit.Explicit=only   # optional: real TimeAPI.io smoke test
```

The default run never calls the real provider. Integration tests replace it with a deterministic fake defined in the test project.

## Troubleshooting

- **`MSSQL_SA_PASSWORD is not set`** when running `docker compose`: create `.env` from `.env.example`.
- **`Connection string 'Attendance' is not configured`**: complete step 2.
- **Login failures for `sa` after changing the password in `.env`**: the existing volume keeps the old password. Reset the local database with `docker compose down -v`, which deletes all local data.
