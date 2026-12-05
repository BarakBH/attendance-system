# Bounded load verification (M4C)

This is evidence that the attendance transactions stay correct and stable under the tested concurrent load. Under
this workload, no measurable degradation of unrelated employees' throughput was observed while one employee was under
heavy same-employee contention; that is an observation on one local machine, not a general guarantee. **It is not a
statement of production capacity.**
See DECISIONS D15.

## Reproduce

```bash
dotnet test tests/Attendance.IntegrationTests --filter "Category=Load" -- xUnit.Explicit=only
```

The test needs Docker (Testcontainers SQL Server). It writes its report to the test output directory (`load-results.md`) and to the test log. It never calls the live time provider and is not part of the default run or CI.

## What is exercised

- **Host:** the real API in process on TestServer: endpoints, cookie authentication, antiforgery, `Idempotency-Key` handling, use cases, EF Core and SQL Server transactions with employee-row locking. Not exercised: Kestrel, TLS and the network.
- **Time provider:** the test-only fake source with a fixed **50 ms** simulated latency, called outside any transaction exactly like the real provider.
- **Database:** SQL Server 2022 Developer Edition in a Testcontainers container on the same machine.

## Workload

| Phase | Description |
|---|---|
| Warm-up | Each of the 50 independent employees does 1 Clock In + Clock Out cycle (not measured). |
| Baseline | 2 companies x 25 employees, one client each (**concurrency 50**). Each employee runs 20 Clock In + Clock Out cycles sequentially with fresh keys: 1,000 cycles = 2,000 mutations. |
| Contended | The same independent workload, running **concurrently** with a contention workload on one separate employee: 25 rounds, each with a burst of 20 Clock Ins sharing one key plus 20 Clock Ins with distinct keys, then the same for Clock Out of the resulting shift, then a replay of both winning keys. |

Latency is client-observed per request, end to end through TestServer. Throughput is the number of independent mutations divided by the phase's wall-clock time.

## Results (three consecutive runs, 2026-12-05)

Environment: Windows 11 (10.0.26300), 28 logical CPUs, 31.8 GB available to .NET, .NET 10.0.10, Docker Desktop 29.1.2, SQL Server 16.0.4325.4 Developer Edition (Testcontainers), all on one workstation.

### Independent employees: baseline versus during contention

| Run | Phase | Mutations/s | Clock In p50 / p95 (ms) | Clock Out p50 / p95 (ms) |
|---|---|---|---|---|
| 1 | Baseline | 562.8 | 82.0 / 125.6 | 80.9 / 106.3 |
| 1 | During contention | 557.3 | 84.2 / 129.5 | 82.0 / 115.4 |
| 2 | Baseline | 500.3 | 96.2 / 133.6 | 91.1 / 123.9 |
| 2 | During contention | 554.3 | 86.4 / 120.2 | 84.2 / 109.5 |
| 3 | Baseline | 563.5 | 86.6 / 113.7 | 82.2 / 109.7 |
| 3 | During contention | 566.8 | 84.7 / 112.6 | 84.4 / 107.3 |

Every independent request succeeded in every phase (2,000 of 2,000 recorded, 0 conflicts, 0 unexpected errors). The difference between the baseline and the contended phase is within the run-to-run variation (run 2's baseline was the slowest phase measured). On this machine, contention on one employee did not measurably affect unrelated employees. That is expected: the lock is taken on the employee row.

### Same-employee contention (25 rounds, 2,050 requests per run)

| Run | Clock In p50 / p95 (ms) | Clock Out p50 / p95 (ms) | Recorded | Replayed | Expected conflicts (409) | Unexpected |
|---|---|---|---|---|---|---|
| 1 | 113.5 / 169.4 | 112.8 / 164.3 | 50 | 354 | 1,646 (`already_clocked_in` 804, `shift_already_closed` 842) | 0 |
| 2 | 114.4 / 180.8 | 111.4 / 162.3 | 50 | 563 | 1,437 (`already_clocked_in` 690, `shift_already_closed` 747) | 0 |
| 3 | 111.0 / 162.7 | 109.0 / 160.1 | 50 | 449 | 1,551 (`already_clocked_in` 823, `shift_already_closed` 728) | 0 |

- In every round exactly **one** Clock In and exactly **one** Clock Out were recorded (25/25 each, all runs).
- When a shared-key request won, the other 19 shared-key requests were replays. When a distinct-key request won, all shared-key requests received an authoritative 409. The replay count therefore varies between runs.
- No `attendance.concurrent_modification` (deadlock-victim) responses occurred in these runs. That is an observation, not a guarantee (D2).
- **Replay safety:** after each round, replaying both winning keys returned `Idempotent-Replayed: true`, and the stored `ClockInUtc`, `ClockOutUtc` and both provider values were byte-for-byte unchanged (0 changes in 50 replays per run).

### Post-run database invariants (each run, checked in SQL Server)

| Invariant | Result |
|---|---|
| At most one open shift per employee | 0 open shifts |
| Ledger rows = recorded successes observed by the clients | 4,150 = 4,150 |
| Shifts = Clock In ledger rows | 2,075 = 2,075 |
| No shift ends before it starts | holds |
| No ledger row references another employee's or company's shift | 0 rows |

## Limitations

- One local workstation. Client, API and database share CPU and memory, and SQL Server runs in Docker Desktop's VM.
- In process (TestServer): no Kestrel, TLS, network latency or reverse proxy.
- Provider latency is simulated (fixed 50 ms). The real TimeAPI.io latency varies, has no SLA and was never load-tested here, out of respect for a free public service.
- Fixed, short workload (seconds, not hours); no soak test, no failure injection under load, and no measurement of database growth.
- The numbers show relative behaviour (independent versus contended) and correctness under concurrency. They are not a capacity or scalability claim.
