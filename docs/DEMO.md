# Submission video script

Target length **about 2 minutes, never more than 3**. The goal is that a reviewer quickly understands what the product does, how it is used, and the few engineering guarantees that matter most. A longer hands-on walkthrough is in [WALKTHROUGH.md](WALKTHROUGH.md); it is not part of the video.

## Preparation (not recorded)

- **Use the running reviewer stack** at `http://localhost:8080` if it is up (check with `docker compose ls`). Nothing needs to be started, and its data is kept. Port 8080 is fixed in `docker-compose.yml`, so do not start a second project while it runs.
- **Or, for empty demo data, use a separate project on another port.** Create a file outside the repository, for example `demo-port.yml`:

  ```yaml
  services:
    app:
      ports: !override
        - "127.0.0.1:8081:8080"
  ```

  Start it with `docker compose -p demo -f docker-compose.yml -f <path>/demo-port.yml up -d --build --wait` and open `http://localhost:8081`. The `demo` project has its own volumes; afterwards, `docker compose -p demo down -v` deletes only those. Never run `down -v` without `-p demo`.
- Prepare the data through the UI a few minutes before recording, so the video never waits on real time: Anna clocks in and out once (a closed shift of a few minutes), then Luca clocks in and stays clocked in.
- Keep three tabs ready: Anna signed in (normal window), `admin@contoso.test` signed in (private window), and the green GitHub Actions run.
- Every timestamp shown is a real TimeAPI.io value. Do not edit or stage data in the database.

## Script

| Time | On screen | Narration (approximate) |
|---|---|---|
| 0:00–0:15 | Terminal: `docker compose ps` for the running stack (started with `docker compose up --build`), then the sign-in page | "A multi-tenant attendance system for a Zurich customer. One command starts the full stack: React, the .NET API and SQL Server." |
| 0:15–0:45 | Anna's page: press **Clock in**; point at the start time with `UTC+01:00`; show the history with the earlier closed shift and its duration | "Employees clock in and out. The timestamp never comes from the browser or the server clock: the API fetches it from an external Europe/Zurich time service. If that service fails, nothing is recorded." |
| 0:45–1:05 | Admin, **Employees**: the list with clocked-in status; press **Deactivate** on Luca, show the refusal | "Administrators manage their own company's employees. Deactivation is soft and is refused while the employee still has an open shift." |
| 1:05–1:30 | Admin, **Company attendance**: set today, **Apply**; the summary above the history | "The summary is computed in SQL Server over every shift that started in the period: exact durations for closed shifts, open shifts counted separately, independent of the paginated history." |
| 1:30–1:55 | Quick cuts: the Network tab showing `Idempotency-Key` on Clock In; the README sequence diagram | "Each Clock In and Clock Out carries an idempotency key. The employee row is locked, every invariant is re-checked in a short transaction, and the shift and its ledger entry commit together, so a retry or a lost response can never create a second event. The tenant always comes from the signed-in user's membership; another company's data returns 404." |
| 1:55–2:10 | GitHub Actions run with four green jobs | "CI runs the backend tests against real SQL Server, the Playwright browser suite and a container smoke test. Decisions, limitations and the review history are in the repository." |

## Rules for the recording

- Show no password other than the public demo password, and never `.env` or user-secrets.
- Claim nothing beyond the README: no production readiness or capacity statements. The Docker stack is local only.
- If TimeAPI.io returns an intermittent error during recording, the page says nothing was recorded; press again or cut the take.
