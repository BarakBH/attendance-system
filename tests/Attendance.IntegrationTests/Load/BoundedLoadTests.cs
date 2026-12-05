using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Attendance.Infrastructure.Persistence;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.IntegrationTests.Load;

/// <summary>
/// Bounded, reproducible load verification (plan WP-C3, docs/PERFORMANCE.md). In process: the real endpoints,
/// authentication, use cases and SQL Server transactions on TestServer (no Kestrel or network), with the test-only time
/// source and a fixed simulated provider latency. Never calls the live provider. Not a statement of production capacity.
/// <list type="bullet">
/// <item>Baseline: 2 companies x 25 employees, one client each (concurrency 50), each doing Clock In + Clock Out cycles.</item>
/// <item>Contended: the same independent workload, running concurrently with rounds of 20 same-key plus 20
/// different-key requests for one separate employee (clarification 4).</item>
/// </list>
/// Run: <c>dotnet test tests/Attendance.IntegrationTests --filter "Category=Load" -- xUnit.Explicit=only</c>
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
[Trait("Category", "Load")]
public sealed class BoundedLoadTests(ApiFactory factory) : ApiTestBase(factory)
{
    private const int Companies = 2;
    private const int EmployeesPerCompany = 25;
    private const int CyclesPerEmployee = 20; // 50 x 20 = 1,000 cycles = 2,000 mutations per phase
    private const int ContentionRounds = 25;
    private const int GroupSize = 20; // 20 same-key + 20 different-key requests per contended operation
    private static readonly TimeSpan ProviderLatency = TimeSpan.FromMilliseconds(50);

    private static readonly HashSet<string> ExpectedConflictCodes =
        ["attendance.already_clocked_in", "attendance.shift_already_closed", "attendance.concurrent_modification"];

    [Fact(Explicit = true)]
    public async Task Bounded_load_with_and_without_same_employee_contention_preserves_all_invariants()
    {
        Time.BeforeReturn(ct => Task.Delay(ProviderLatency, ct));

        var independent = new List<(ApiClient Client, Guid EmployeeId)>();
        for (var c = 0; c < Companies; c++)
        {
            var companyId = await Factory.CreateCompanyAsync();
            for (var e = 0; e < EmployeesPerCompany; e++)
            {
                var (client, employee) = await SignInNewAsync(companyId);
                independent.Add((client, employee.Id));
            }
        }

        var (contendedClient, contended) = await SignInNewAsync(await Factory.CreateCompanyAsync());

        var warmUp = new Recorder();
        await RunIndependentAsync(independent, cycles: 1, warmUp);

        var baseline = new Recorder();
        var baselineElapsed = await RunIndependentAsync(independent, CyclesPerEmployee, baseline);

        var contendedIndependent = new Recorder();
        var contention = new Recorder();
        var contentionCheck = new ContentionCheck();
        var stopwatch = Stopwatch.StartNew();
        var independentTask = RunIndependentAsync(independent, CyclesPerEmployee, contendedIndependent);
        var contentionTask = RunContentionAsync(contendedClient, contended.Id, contention, contentionCheck);
        var contendedElapsed = await independentTask;
        await contentionTask;
        stopwatch.Stop();

        var invariants = await CheckInvariantsAsync(
            independent.Select(i => i.EmployeeId).Append(contended.Id).ToHashSet(),
            warmUp.Recorded + baseline.Recorded + contendedIndependent.Recorded + contention.Recorded);

        var report = Report(baseline, baselineElapsed, contendedIndependent, contendedElapsed, contention, contentionCheck, invariants, await SqlServerVersionAsync());
        var path = Path.Combine(AppContext.BaseDirectory, "load-results.md");
        await File.WriteAllTextAsync(path, report);
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine($"Report written to {path}");

        Assert.Equal(0, warmUp.Unexpected + baseline.Unexpected + contendedIndependent.Unexpected + contention.Unexpected);
        Assert.Equal(0, baseline.Conflicts + contendedIndependent.Conflicts); // independent employees never conflict
        Assert.Equal(ContentionRounds, contentionCheck.SingleRecordedClockIns);
        Assert.Equal(ContentionRounds, contentionCheck.SingleRecordedClockOuts);
        Assert.Equal(0, contentionCheck.TimestampChangesAfterReplay);
        Assert.Empty(invariants.Violations);
    }

    /// <summary>Each employee runs its cycles sequentially; all employees run in parallel.</summary>
    private static async Task<TimeSpan> RunIndependentAsync(List<(ApiClient Client, Guid EmployeeId)> employees, int cycles, Recorder recorder)
    {
        var stopwatch = Stopwatch.StartNew();
        await Task.WhenAll(employees.Select(async e =>
        {
            for (var i = 0; i < cycles; i++)
            {
                var clockIn = await recorder.SendAsync("clock_in", () => e.Client.ClockInAsync());
                if (clockIn.Status != HttpStatusCode.Created || clockIn.ShiftId is not { } shiftId)
                {
                    continue;
                }

                await recorder.SendAsync("clock_out", () => e.Client.ClockOutAsync(shiftId));
            }
        }));
        return stopwatch.Elapsed;
    }

    /// <summary>
    /// Per round: 20 Clock Ins with one key race 20 Clock Ins with distinct keys, then the same for Clock Out of the
    /// resulting shift. Exactly one request of each burst may record; afterwards the winning keys are replayed and the
    /// stored timestamps must be unchanged.
    /// </summary>
    private async Task RunContentionAsync(ApiClient client, Guid employeeId, Recorder recorder, ContentionCheck check)
    {
        for (var round = 0; round < ContentionRounds; round++)
        {
            var inBurst = await BurstAsync(recorder, "clock_in", key => client.ClockInAsync(key));
            if (inBurst.Recorded.Count == 1)
            {
                check.SingleRecordedClockIns++;
            }

            var shiftId = inBurst.Recorded.Single().ShiftId!.Value;
            var outBurst = await BurstAsync(recorder, "clock_out", key => client.ClockOutAsync(shiftId, key));
            if (outBurst.Recorded.Count == 1)
            {
                check.SingleRecordedClockOuts++;
            }

            var before = (await ShiftsOfAsync(employeeId)).Single(s => s.Id == shiftId);
            var replayIn = await recorder.SendAsync("clock_in", () => client.ClockInAsync(inBurst.Recorded.Single().Key));
            var replayOut = await recorder.SendAsync("clock_out", () => client.ClockOutAsync(shiftId, outBurst.Recorded.Single().Key));
            var after = (await ShiftsOfAsync(employeeId)).Single(s => s.Id == shiftId);

            if (!replayIn.Replayed || !replayOut.Replayed
                || before.ClockInUtc != after.ClockInUtc || before.ClockOutUtc != after.ClockOutUtc
                || before.ClockInProviderValue != after.ClockInProviderValue || before.ClockOutProviderValue != after.ClockOutProviderValue)
            {
                check.TimestampChangesAfterReplay++;
            }
        }
    }

    private static async Task<(List<Outcome> Recorded, Outcome[] All)> BurstAsync(Recorder recorder, string operation, Func<Guid, Task<HttpResponseMessage>> send)
    {
        var sharedKey = Guid.NewGuid();
        var keys = Enumerable.Repeat(sharedKey, GroupSize).Concat(Enumerable.Range(0, GroupSize).Select(_ => Guid.NewGuid())).ToArray();
        var all = await Task.WhenAll(keys.Select(key => recorder.SendAsync(operation, () => send(key), key)));
        return (all.Where(o => o.IsRecorded).ToList(), all);
    }

    private async Task<Invariants> CheckInvariantsAsync(HashSet<Guid> employeeIds, int recordedByClients)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        var shifts = await db.WorkShifts.AsNoTracking().Where(s => employeeIds.Contains(s.EmployeeId)).ToListAsync();
        var ledger = await db.AttendanceRequests.AsNoTracking().Where(r => employeeIds.Contains(r.EmployeeId)).ToListAsync();
        var mismatchedOwners = await (
            from r in db.AttendanceRequests
            join s in db.WorkShifts on r.ShiftId equals s.Id
            where s.EmployeeId != r.EmployeeId || s.CompanyId != r.CompanyId
            select r).CountAsync();

        var violations = new List<string>();
        var maxOpen = shifts.Where(s => s.IsOpen).GroupBy(s => s.EmployeeId).Select(g => g.Count()).DefaultIfEmpty(0).Max();
        if (maxOpen > 1)
        {
            violations.Add($"an employee has {maxOpen} open shifts");
        }

        if (ledger.Count != recordedByClients)
        {
            violations.Add($"ledger rows ({ledger.Count}) != recorded successes observed by clients ({recordedByClients})");
        }

        if (shifts.Count != ledger.Count(r => r.Operation == global::Attendance.Application.Attendance.AttendanceOperation.ClockIn))
        {
            violations.Add("shift count != Clock In ledger rows");
        }

        if (shifts.Any(s => s.ClockOutUtc < s.ClockInUtc))
        {
            violations.Add("a shift ends before it starts");
        }

        if (mismatchedOwners != 0)
        {
            violations.Add($"{mismatchedOwners} ledger rows reference another employee's or company's shift");
        }

        return new Invariants(shifts.Count, shifts.Count(s => s.IsOpen), maxOpen, ledger.Count, recordedByClients, mismatchedOwners, violations);
    }

    private async Task<string> SqlServerVersionAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        var version = await db.Database.SqlQueryRaw<string>("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) + ' ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS [Value]").SingleAsync();
        return version;
    }

    private static string Report(
        Recorder baseline, TimeSpan baselineElapsed, Recorder contendedIndependent, TimeSpan contendedElapsed,
        Recorder contention, ContentionCheck check, Invariants invariants, string sqlVersion)
    {
        static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Environment: {RuntimeInformation.OSDescription}; {Environment.ProcessorCount} logical CPUs; {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024 * 1024.0):0.0} GB available to .NET; {RuntimeInformation.FrameworkDescription}; SQL Server {sqlVersion} (Testcontainers)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Workload: {Companies * EmployeesPerCompany} independent employees (concurrency {Companies * EmployeesPerCompany}), {CyclesPerEmployee} cycles each; simulated provider latency {ProviderLatency.TotalMilliseconds} ms; contention: {ContentionRounds} rounds x ({GroupSize} same-key + {GroupSize} different-key) per operation");
        sb.AppendLine();
        sb.AppendLine("| Phase | Operation | Requests | Throughput (req/s) | p50 (ms) | p95 (ms) | max (ms) |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        void Rows(string phase, Recorder r, TimeSpan? elapsed)
        {
            foreach (var op in new[] { "clock_in", "clock_out" })
            {
                var l = r.Latencies(op);
                var throughput = elapsed is { } e ? F(r.Count(op) / e.TotalSeconds) : "n/a";
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {phase} | {op} | {r.Count(op)} | {throughput} | {F(Percentile(l, 0.50))} | {F(Percentile(l, 0.95))} | {F(l.DefaultIfEmpty(0).Max())} |");
            }
        }

        Rows("Baseline (independent only)", baseline, baselineElapsed);
        Rows("Independent, during contention", contendedIndependent, contendedElapsed);
        Rows("Contention (one employee)", contention, null);
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Independent mutations/s: baseline {F(baseline.Total / baselineElapsed.TotalSeconds)} ({F(baselineElapsed.TotalSeconds)} s), during contention {F(contendedIndependent.Total / contendedElapsed.TotalSeconds)} ({F(contendedElapsed.TotalSeconds)} s)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Outcomes: baseline {baseline.Summary()}; independent during contention {contendedIndependent.Summary()}; contention {contention.Summary()}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Contention: bursts with exactly one recorded Clock In {check.SingleRecordedClockIns}/{ContentionRounds}, Clock Out {check.SingleRecordedClockOuts}/{ContentionRounds}; replays that changed a stored timestamp: {check.TimestampChangesAfterReplay}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Invariants: shifts {invariants.Shifts}, open {invariants.Open}, max open per employee {invariants.MaxOpenPerEmployee}, ledger rows {invariants.LedgerRows} = recorded successes {invariants.RecordedByClients}, cross-owner ledger rows {invariants.MismatchedOwners}; violations: {(invariants.Violations.Count == 0 ? "none" : string.Join("; ", invariants.Violations))}");
        return sb.ToString();
    }

    private static double Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    private sealed record Outcome(HttpStatusCode Status, string? Code, bool Replayed, Guid? ShiftId, Guid Key)
    {
        public bool IsRecorded => !Replayed && Status is HttpStatusCode.Created or HttpStatusCode.OK;
    }

    private sealed record Invariants(int Shifts, int Open, int MaxOpenPerEmployee, int LedgerRows, int RecordedByClients, int MismatchedOwners, List<string> Violations);

    private sealed class ContentionCheck
    {
        public int SingleRecordedClockIns { get; set; }

        public int SingleRecordedClockOuts { get; set; }

        public int TimestampChangesAfterReplay { get; set; }
    }

    /// <summary>Thread-safe latency and outcome recording. Latency is client-observed, end to end through TestServer.</summary>
    private sealed class Recorder
    {
        private readonly ConcurrentBag<(string Operation, double Milliseconds)> _latencies = [];
        private readonly ConcurrentDictionary<string, int> _outcomes = new();
        private int _recorded;
        private int _unexpected;
        private int _conflicts;

        public int Recorded => _recorded;

        public int Unexpected => _unexpected;

        public int Conflicts => _conflicts;

        public int Total => _latencies.Count;

        public int Count(string operation) => _latencies.Count(l => l.Operation == operation);

        public List<double> Latencies(string operation) => _latencies.Where(l => l.Operation == operation).Select(l => l.Milliseconds).Order().ToList();

        public string Summary() => string.Join(", ", _outcomes.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => $"{o.Key} {o.Value}"));

        public async Task<Outcome> SendAsync(string operation, Func<Task<HttpResponseMessage>> send, Guid key = default)
        {
            var stopwatch = Stopwatch.StartNew();
            using var response = await send();
            var body = await response.Content.ReadAsStringAsync();
            stopwatch.Stop();
            _latencies.Add((operation, stopwatch.Elapsed.TotalMilliseconds));

            var replayed = response.Headers.TryGetValues("Idempotent-Replayed", out var values) && values.Single() == "true";
            string? code = null;
            Guid? shiftId = null;
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(body);
                shiftId = json.RootElement.GetProperty("id").GetGuid();
            }
            else if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                using var json = JsonDocument.Parse(body);
                code = json.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
            }

            var outcome = new Outcome(response.StatusCode, code, replayed, shiftId, key);
            string label;
            if (outcome.IsRecorded)
            {
                Interlocked.Increment(ref _recorded);
                label = "recorded";
            }
            else if (replayed && response.IsSuccessStatusCode)
            {
                label = "replayed";
            }
            else if (response.StatusCode == HttpStatusCode.Conflict && code is not null && ExpectedConflictCodes.Contains(code))
            {
                Interlocked.Increment(ref _conflicts);
                label = code;
            }
            else
            {
                Interlocked.Increment(ref _unexpected);
                label = $"unexpected {(int)response.StatusCode} {code}";
            }

            _outcomes.AddOrUpdate(label, 1, (_, n) => n + 1);
            return outcome;
        }
    }
}
