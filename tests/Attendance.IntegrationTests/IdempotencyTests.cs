using System.Net;
using Attendance.Application.Attendance;
using Attendance.Application.Time;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.IntegrationTests;

/// <summary>
/// Durable request idempotency for Clock In / Clock Out (DECISIONS D1), against real SQL Server. Every test asserts
/// the persisted invariants (shift rows, ledger rows, original provider timestamps, provider call counts), not only
/// status codes. Guarantee under test: at most one attendance event per (company, employee, key).
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
public sealed class IdempotencyTests(ApiFactory factory) : ApiTestBase(factory)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Lost_response_retry_replays_the_committed_clock_in_without_calling_the_provider()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        var shiftId = await ClockInAsync(client, key);
        var original = Assert.Single(await ShiftsOfAsync(employee.Id));
        var calls = Time.Calls;

        using var retry = await client.ClockInAsync(key);

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.True(IsReplay(retry));
        Assert.Equal(shiftId, (await JsonAsync(retry)).GetProperty("id").GetGuid());
        Assert.Equal(calls, Time.Calls);
        var persisted = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(original.ClockInUtc, persisted.ClockInUtc);
        Assert.Equal(original.ClockInProviderValue, persisted.ClockInProviderValue);
        var entry = Assert.Single(await LedgerOfAsync(employee.Id));
        Assert.Equal((key, AttendanceOperation.ClockIn, shiftId), (entry.RequestKey, entry.Operation, entry.ShiftId));
    }

    [Fact]
    public async Task Clock_out_replay_preserves_the_original_clock_out_timestamp()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var shiftId = await ClockInAsync(client);
        var outKey = Guid.NewGuid();
        await ClockOutAsync(client, shiftId, outKey);
        var closed = Assert.Single(await ShiftsOfAsync(employee.Id));
        var calls = Time.Calls;

        using var retry = await client.ClockOutAsync(shiftId, outKey);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(IsReplay(retry));
        Assert.Equal(calls, Time.Calls);
        var persisted = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(closed.ClockOutUtc, persisted.ClockOutUtc);
        Assert.Equal(closed.ClockOutProviderValue, persisted.ClockOutProviderValue);
        Assert.Equal(closed.RowVersion, persisted.RowVersion);
        Assert.Equal(2, (await LedgerOfAsync(employee.Id)).Count);
    }

    [Fact]
    public async Task Delayed_clock_in_replay_after_the_original_and_a_later_shift_closed_creates_nothing()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var firstKey = Guid.NewGuid();
        var first = await ClockInAsync(client, firstKey);
        await ClockOutAsync(client, first);
        var second = await ClockInAsync(client);
        await ClockOutAsync(client, second);
        var calls = Time.Calls;

        using var lateReplay = await client.ClockInAsync(firstKey);

        Assert.Equal(HttpStatusCode.Created, lateReplay.StatusCode);
        Assert.True(IsReplay(lateReplay));
        var body = await JsonAsync(lateReplay);
        Assert.Equal(first, body.GetProperty("id").GetGuid());
        Assert.NotNull(body.GetProperty("clockOutUtc").GetString()); // current representation: the shift is closed now
        Assert.Equal(calls, Time.Calls);
        Assert.Equal(2, (await ShiftsOfAsync(employee.Id)).Count);
        Assert.Equal(4, (await LedgerOfAsync(employee.Id)).Count);
    }

    [Fact]
    public async Task Delayed_clock_out_replay_while_another_shift_is_open_leaves_that_shift_open()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var first = await ClockInAsync(client);
        var outKey = Guid.NewGuid();
        await ClockOutAsync(client, first, outKey);
        var open = await ClockInAsync(client);

        using var lateReplay = await client.ClockOutAsync(first, outKey);

        Assert.Equal(HttpStatusCode.OK, lateReplay.StatusCode);
        Assert.True(IsReplay(lateReplay));
        Assert.Equal(first, (await JsonAsync(lateReplay)).GetProperty("id").GetGuid());
        Assert.Null((await ShiftsOfAsync(employee.Id)).Single(s => s.Id == open).ClockOutUtc);
    }

    [Fact]
    public async Task Replay_succeeds_while_the_time_provider_is_unavailable()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        var shiftId = await ClockInAsync(client, key);
        Time.FailWith(TimeErrors.ProviderUnavailable);
        var calls = Time.Calls;

        using var replay = await client.ClockInAsync(key);

        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.True(IsReplay(replay));
        Assert.Equal(shiftId, (await JsonAsync(replay)).GetProperty("id").GetGuid());
        Assert.Equal(calls, Time.Calls);
        Assert.Single(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Provider_failure_does_not_poison_the_key()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        Time.FailWith(TimeErrors.ProviderUnavailable);

        using (var failed = await client.ClockInAsync(key))
        {
            await AssertProblemAsync(failed, HttpStatusCode.ServiceUnavailable, "time.provider_unavailable");
        }

        Assert.Empty(await LedgerOfAsync(employee.Id));
        Time.Reset();

        using var retry = await client.ClockInAsync(key);

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.False(IsReplay(retry));
        Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Single(await LedgerOfAsync(employee.Id));
    }

    [Fact]
    public async Task Clock_out_key_reused_for_a_different_shift_is_rejected_and_writes_nothing()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var first = await ClockInAsync(client);
        var outKey = Guid.NewGuid();
        await ClockOutAsync(client, first, outKey);
        var open = await ClockInAsync(client);
        var calls = Time.Calls;

        using var reused = await client.ClockOutAsync(open, outKey);

        await AssertProblemAsync(reused, (HttpStatusCode)422, "attendance.idempotency_key_reused");
        Assert.Equal(calls, Time.Calls);
        Assert.Null((await ShiftsOfAsync(employee.Id)).Single(s => s.Id == open).ClockOutUtc);
        Assert.Equal(3, (await LedgerOfAsync(employee.Id)).Count);
    }

    [Fact]
    public async Task Key_reused_across_operations_is_rejected_and_writes_nothing()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        var shiftId = await ClockInAsync(client, key);

        using var reused = await client.ClockOutAsync(shiftId, key);

        await AssertProblemAsync(reused, (HttpStatusCode)422, "attendance.idempotency_key_reused");
        Assert.Null(Assert.Single(await ShiftsOfAsync(employee.Id)).ClockOutUtc);
        Assert.Single(await LedgerOfAsync(employee.Id));
    }

    [Fact]
    public async Task The_same_key_used_by_different_employees_and_tenants_records_independent_events()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var companyB = await Factory.CreateCompanyAsync();
        var key = Guid.NewGuid();
        var employees = new[]
        {
            await SignInNewAsync(companyA),
            await SignInNewAsync(companyA),
            await SignInNewAsync(companyB),
        };

        foreach (var (client, employee) in employees)
        {
            using var response = await client.ClockInAsync(key);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.False(IsReplay(response));
            Assert.Single(await ShiftsOfAsync(employee.Id));
            Assert.Equal(key, Assert.Single(await LedgerOfAsync(employee.Id)).RequestKey);
        }
    }

    [Fact]
    public async Task Deactivated_employee_cannot_replay()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        var shiftId = await ClockInAsync(client, key);
        await ClockOutAsync(client, shiftId);
        await Factory.DeactivateInDatabaseAsync(employee.Id);

        using var replay = await client.ClockInAsync(key);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Theory]
    [InlineData("")]                                                                         // missing
    [InlineData("not-a-uuid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]                                     // empty UUID
    [InlineData("{6f9619ff-8b86-d011-b42d-00cf4fc964ff}")]                                   // non-canonical form
    [InlineData("6f9619ff-8b86-d011-b42d-00cf4fc964ff|7f9619ff-8b86-d011-b42d-00cf4fc964ff")] // two header values
    public async Task Missing_malformed_or_multiple_keys_are_rejected_before_any_work(string headerValues)
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());

        using var response = await client.PostAsync("/api/attendance/me/clock-in", configure: request =>
        {
            request.Headers.Remove(ApiClient.IdempotencyKeyHeader);
            foreach (var value in headerValues.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                request.Headers.TryAddWithoutValidation(ApiClient.IdempotencyKeyHeader, value);
            }
        });

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "request.idempotency_key_invalid");
        Assert.Equal(0, Time.Calls);
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Parallel_same_key_clock_in_records_one_event_and_replays_the_rest()
    {
        const int parallel = 10;
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        // All requests pass the lock-free checks and hold a provider timestamp before racing for the employee lock.
        using var barrier = new Barrier(parallel);
        Time.BeforeReturn(_ => Task.Run(() => barrier.SignalAndWait(Wait)));

        var responses = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => client.ClockInAsync(key)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(1, responses.Count(r => !IsReplay(r)));
        var ids = await Task.WhenAll(responses.Select(async r => (await JsonAsync(r)).GetProperty("id").GetGuid()));
        Assert.Single(ids.Distinct());
        Assert.Equal(parallel, Time.Calls); // concurrent first attempts may each call the provider; only one commits
        Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Single(await LedgerOfAsync(employee.Id));
        DisposeAll(responses);
    }

    [Fact]
    public async Task Parallel_same_key_clock_out_closes_once_and_keeps_the_winning_timestamp()
    {
        const int parallel = 10;
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var shiftId = await ClockInAsync(client);
        var key = Guid.NewGuid();
        using var barrier = new Barrier(parallel);
        Time.BeforeReturn(_ => Task.Run(() => barrier.SignalAndWait(Wait)));

        var responses = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => client.ClockOutAsync(shiftId, key)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var winner = Assert.Single(responses, r => !IsReplay(r));
        var persisted = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal((await JsonAsync(winner)).GetProperty("clockOutUtc").GetDateTime().ToUniversalTime(), persisted.ClockOutUtc);
        foreach (var replay in responses.Where(IsReplay))
        {
            Assert.Equal(persisted.ClockOutUtc, (await JsonAsync(replay)).GetProperty("clockOutUtc").GetDateTime().ToUniversalTime());
        }

        Assert.Equal(2, (await LedgerOfAsync(employee.Id)).Count);
        DisposeAll(responses);
    }

    [Fact]
    public async Task Same_key_raced_across_clock_in_and_clock_out_commits_at_most_one_event()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var shiftId = await ClockInAsync(client);
        var key = Guid.NewGuid();

        var responses = await Task.WhenAll(client.ClockOutAsync(shiftId, key), client.ClockInAsync(key));

        var keyed = (await LedgerOfAsync(employee.Id)).Where(r => r.RequestKey == key).ToList();
        var entry = Assert.Single(keyed);
        Assert.Equal(AttendanceOperation.ClockOut, entry.Operation); // Clock In cannot commit while the shift is open
        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        Assert.Contains(responses[1].StatusCode, new[] { HttpStatusCode.Conflict, (HttpStatusCode)422 });
        Assert.NotNull(Assert.Single(await ShiftsOfAsync(employee.Id)).ClockOutUtc);
        DisposeAll(responses);
    }

    [Fact]
    public async Task Same_key_committed_between_lookup_and_pre_check_is_replayed_not_reported_as_conflict()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        var bAtPreCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Request B has already missed the key in its lock-free lookup; hold it just before its state pre-check.
        Commands.HoldNextTagged(AttendanceStore.PreCheckTag, async ct =>
        {
            bAtPreCheck.TrySetResult();
            await releaseB.Task.WaitAsync(Wait, ct);
        });

        var b = client.ClockInAsync(key);
        await bAtPreCheck.Task.WaitAsync(Wait);
        using var a = await client.ClockInAsync(key); // request A with the same key commits meanwhile
        releaseB.SetResult();
        using var bResponse = await b;

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.False(IsReplay(a));
        Assert.Equal(HttpStatusCode.Created, bResponse.StatusCode); // without lock resolution this was 409
        Assert.True(IsReplay(bResponse));
        Assert.Equal((await JsonAsync(a)).GetProperty("id").GetGuid(), (await JsonAsync(bResponse)).GetProperty("id").GetGuid());
        Assert.Equal(1, Time.Calls);
        Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Single(await LedgerOfAsync(employee.Id));
    }

    [Fact]
    public async Task Ledger_and_shift_are_persisted_atomically()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var key = Guid.NewGuid();
        // The batch containing both INSERTs executes; then the command fails, so the transaction must undo both.
        Commands.FailAfterNext("INSERT INTO [AttendanceRequests]");

        using (var failed = await client.ClockInAsync(key))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.Empty(await ShiftsOfAsync(employee.Id));
        Assert.Empty(await LedgerOfAsync(employee.Id));

        using var retry = await client.ClockInAsync(key); // the rolled-back attempt did not poison the key
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.False(IsReplay(retry));
    }

    [Fact]
    public async Task Shift_created_before_the_ledger_existed_stays_readable_and_closable()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
            db.WorkShifts.Add(Domain.Attendance.WorkShift.Open(employee.CompanyId, employee.Id, FakeExternalTimeSource.Create(Utc(2026, 1, 5, 6, 0)), null).Value);
            await db.SaveChangesAsync();
        }

        var legacy = Assert.Single(await ShiftsOfAsync(employee.Id));
        var current = await JsonAsync(await client.GetAsync("/api/attendance/me/current"));
        Assert.Equal(legacy.Id, current.GetProperty("openShift").GetProperty("id").GetGuid());

        await ClockOutAsync(client, legacy.Id);

        Assert.NotNull(Assert.Single(await ShiftsOfAsync(employee.Id)).ClockOutUtc);
        var entry = Assert.Single(await LedgerOfAsync(employee.Id));
        Assert.Equal((AttendanceOperation.ClockOut, legacy.Id), (entry.Operation, entry.ShiftId));
    }

    [Fact]
    public async Task Request_lookup_returns_only_the_callers_committed_requests()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);
        var (other, _) = await SignInNewAsync(company);
        var key = Guid.NewGuid();
        var shiftId = await ClockInAsync(client, key);

        var found = await client.GetAsync($"/api/attendance/me/requests/{key}");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        var body = await JsonAsync(found);
        Assert.Equal("ClockIn", body.GetProperty("operation").GetString());
        Assert.Equal(shiftId, body.GetProperty("shift").GetProperty("id").GetGuid());

        await AssertProblemAsync(await client.GetAsync($"/api/attendance/me/requests/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "attendance.request_not_found");
        await AssertProblemAsync(await other.GetAsync($"/api/attendance/me/requests/{key}"), HttpStatusCode.NotFound, "attendance.request_not_found");
    }

    [Fact]
    public async Task Administrators_record_their_own_attendance_with_the_same_guarantees()
    {
        var (admin, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync(), EmployeeRole.CompanyAdmin);
        var key = Guid.NewGuid();
        await ClockInAsync(admin, key);

        using var replay = await admin.ClockInAsync(key);

        Assert.True(IsReplay(replay));
        Assert.Single(await ShiftsOfAsync(employee.Id));
    }

    private static void DisposeAll(IEnumerable<HttpResponseMessage> responses)
    {
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }
}
