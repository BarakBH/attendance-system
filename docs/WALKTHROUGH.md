# Technical walkthrough (optional reviewer documentation)

A longer, hands-on walkthrough for reviewers who want to exercise the system themselves, about 12 minutes. It is not the submission video script; that is [DEMO.md](DEMO.md). It uses the Docker reviewer stack and the public demo accounts (password `Demo-Passw0rd`). Every attendance timestamp in it is a real TimeAPI.io value.

## Preparation

```bash
docker compose up --build            # wait until "app" is healthy, then open http://localhost:8080
```

- If a reviewer stack is already running on port 8080, use it; do not start a second project on the same port. For empty demo data, start a separately named project on another port as described in [DEMO.md](DEMO.md#preparation-not-recorded).
- Open two browser profiles, or one normal and one private window, so that two users can be signed in at the same time.
- Keep the browser developer tools open on the Network tab for steps 4 and 5.

## 1. One-command setup (1 min)

- Show `docker compose ps`: `sqlserver` and `app` healthy, only `127.0.0.1:8080` published, SQL Server not published.
- Mention what the stack is: `Development` environment, migrations and seed on start, local only (README, D17).

## 2. Employee flow (2 min)

1. Sign in as `anna.meier@contoso.test` and press **Clock in**.
2. Point out the shift start in Zurich time with its UTC offset. In the Network tab, show that the request has no body and carries an `Idempotency-Key`, and that the response contains the provider value and the `...Z` UTC instant.
3. After a minute, press **Clock out** and show the history row with the duration computed by the server.

## 3. Administration and immediate deactivation (2 min)

1. In the second window, sign in as `admin@contoso.test` and open **Employees**.
2. Submit the create form empty to show the validation messages, then create an employee. Sign in as that employee in the first window.
3. As the admin, deactivate the new employee. In the employee window, press **Clock in**: the request is rejected with "Your session has ended" and nothing is recorded, because the membership is checked on every request (D3).
4. Sign Anna in again in the first window and clock in. As the admin, try to deactivate Anna: it is refused while she has an open shift (D2).

## 4. Uncertain outcomes and same-key retries (2 min)

1. As Anna (clocked in), add a request-blocking pattern for `*clock-out*` in the Network tab and press **Clock out**. The request never reaches the server, so the browser sees a network failure.
2. The page does not guess: it keeps the operation, asks the read-only lookup `GET /api/attendance/me/requests/{key}` (404, nothing committed) and shows *Retry Clock out (same request)*, *Check again* and *Discard*. Reloading the page keeps this state.
3. Remove the blocking pattern and press *Retry Clock out (same request)*: the Clock Out is recorded once.
4. A response lost **after** the server committed cannot be produced reliably with DevTools. Show the E2E tests instead: `Committed_clock_in_with_lost_response_is_reconciled_after_reload_without_a_duplicate` (the reload confirms the committed Clock In; one request, one provider call, one shift) and `Explicit_same_key_retry_of_a_committed_clock_out_replays_without_changing_the_record` (`Idempotent-Replayed: true`, unchanged timestamps, one ledger row) (D1).

## 5. Provider failure (1 min)

- Block `timeapi.io` for the API container or disconnect the host network briefly, then press **Clock in**: the page says the time service is unavailable and that nothing was recorded (503 with `Retry-After`).
- If changing the network is impractical during a recording, show the E2E test `Provider_failure_records_nothing_and_the_next_attempt_succeeds` instead. TimeAPI.io also returns intermittent 502s on its own; when that happens during the demo, the page shows the same message and the next press works.

## 6. Company attendance and summary (2 min)

1. As `admin@contoso.test`, open **Company attendance**, set *From* and *To* to today and press **Apply**.
2. Explain the summary: per employee, closed shifts, open shifts and worked time (`h:mm`). Open shifts are counted but not timed. An inactive employee with shifts in the period is still listed. The totals are computed in SQL Server over all matching shifts, so they do not depend on the history page below (D16).
3. Mention the semantics briefly: a shift counts in full on its Zurich clock-in date, durations are exact UTC differences, and there are no payroll rules.

## 7. Tenant isolation (1 min)

1. Sign in as `admin@fabrikam.test`: Contoso's employees and shifts are absent from every page and from the summary.
2. In the console, request a Contoso employee by ID, for example `fetch('/api/employees/<contoso id>')`, and show the 404 (D9).

## 8. Engineering evidence (1 min)

- The GitHub Actions run: backend tests against real SQL Server, frontend lint and build, the Playwright suite and the container smoke test.
- `docs/PERFORMANCE.md`: measured local results and their limits.
- `DECISIONS.md` for trade-offs, and `docs/AI_COLLABORATION.md` for how AI assistance was reviewed.

## Cleanup

`docker compose down` keeps the data. If you used the separate `demo` project, `docker compose -p demo down -v` deletes only its volumes.
