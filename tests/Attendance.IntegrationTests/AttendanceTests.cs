using System.Net;
using Attendance.Application.Time;
using Attendance.IntegrationTests.Infrastructure;

namespace Attendance.IntegrationTests;

[Collection(ApiFixtureDefinition.Name)]
public sealed class AttendanceTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task Clock_in_persists_exact_provider_timestamp_and_round_trips_as_utc()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        var instant = Utc(2026, 12, 5, 7, 10, 22).AddTicks(4646617); // full datetime2(7) precision
        Time.Enqueue(instant);

        using var response = await client.PostAsync("/api/attendance/me/clock-in");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"clockInUtc\":\"2026-12-05T07:10:22.4646617Z\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"clockInZurich\":\"2026-12-05T08:10:22.4646617+01:00\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"timeSource\":\"fake-provider\"", raw, StringComparison.Ordinal);

        var shift = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(instant, shift.ClockInUtc);
        Assert.Equal(DateTimeKind.Utc, shift.ClockInUtc.Kind);
        Assert.Equal(3600, shift.ClockInUtcOffsetSeconds);
        Assert.Equal("2026-12-05T08:10:22.4646617+01:00", shift.ClockInProviderValue);
        Assert.Equal(employee.CompanyId, shift.CompanyId);
        Assert.Null(shift.ClockOutUtc);
    }

    [Fact]
    public async Task Full_day_clock_in_out_twice_reports_status_and_history_newest_first()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);
        Time.Enqueue(Utc(2026, 12, 7, 7, 0), Utc(2026, 12, 7, 11, 30), Utc(2026, 12, 7, 12, 15), Utc(2026, 12, 7, 16, 45));

        var current = await JsonAsync(await client.GetAsync("/api/attendance/me/current"));
        Assert.Equal("ClockedOut", current.GetProperty("status").GetString());

        var first = await ClockInAsync(client);
        current = await JsonAsync(await client.GetAsync("/api/attendance/me/current"));
        Assert.Equal("ClockedIn", current.GetProperty("status").GetString());
        Assert.Equal(first, current.GetProperty("openShift").GetProperty("id").GetGuid());

        using (var clockOut = await client.PostAsync($"/api/attendance/me/shifts/{first}/clock-out"))
        {
            Assert.Equal(HttpStatusCode.OK, clockOut.StatusCode);
            var closed = await JsonAsync(clockOut);
            Assert.Equal(4.5 * 3600, closed.GetProperty("durationSeconds").GetInt64());
            Assert.Equal("2026-12-07T12:30:00+01:00", closed.GetProperty("clockOutZurich").GetString());
        }

        var second = await ClockInAsync(client);
        await ClockOutAsync(client, second);

        var history = await JsonAsync(await client.GetAsync("/api/attendance/me/shifts"));
        Assert.Equal(2, history.GetProperty("totalCount").GetInt32());
        var items = history.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([second, first], items.Select(i => i.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Duplicate_clock_in_is_rejected_without_calling_the_provider()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        await ClockInAsync(client);
        var callsAfterFirst = Time.Calls;

        using var duplicate = await client.PostAsync("/api/attendance/me/clock-in");

        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "attendance.already_clocked_in");
        Assert.Equal(callsAfterFirst, Time.Calls);
        Assert.Single(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Duplicate_clock_out_is_rejected_and_closed_shift_is_unchanged()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        var shiftId = await ClockInAsync(client);
        await ClockOutAsync(client, shiftId);
        var closedBefore = Assert.Single(await ShiftsOfAsync(employee.Id));

        using var duplicate = await client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");

        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "attendance.shift_already_closed");
        var closedAfter = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(closedBefore.ClockOutUtc, closedAfter.ClockOutUtc);
        Assert.Equal(closedBefore.RowVersion, closedAfter.RowVersion);
    }

    [Fact]
    public async Task Delayed_clock_out_retry_for_an_old_shift_does_not_close_the_new_shift()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        var oldShift = await ClockInAsync(client);
        await ClockOutAsync(client, oldShift);
        var newShift = await ClockInAsync(client);

        using var lateRetry = await client.PostAsync($"/api/attendance/me/shifts/{oldShift}/clock-out");

        await AssertProblemAsync(lateRetry, HttpStatusCode.Conflict, "attendance.shift_already_closed");
        var shifts = await ShiftsOfAsync(employee.Id);
        Assert.Null(shifts.Single(s => s.Id == newShift).ClockOutUtc);
    }

    [Fact]
    public async Task Provider_failure_on_clock_in_returns_503_and_persists_nothing()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        Time.FailWith(TimeErrors.ProviderUnavailable);

        using var response = await client.PostAsync("/api/attendance/me/clock-in");

        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "time.provider_unavailable");
        Assert.True(response.Headers.RetryAfter is not null, "Retry-After header expected");
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Invalid_provider_response_on_clock_out_returns_503_and_shift_stays_open()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        var shiftId = await ClockInAsync(client);
        Time.FailWith(TimeErrors.InvalidProviderResponse);

        using var response = await client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");

        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "time.provider_invalid_response");
        Assert.Null(Assert.Single(await ShiftsOfAsync(employee.Id)).ClockOutUtc);
    }

    [Fact]
    public async Task Provider_instant_before_previous_clock_out_is_rejected()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        Time.Enqueue(Utc(2026, 12, 7, 8, 0), Utc(2026, 12, 7, 12, 0), Utc(2026, 12, 7, 11, 59));
        var shiftId = await ClockInAsync(client);
        await ClockOutAsync(client, shiftId);

        using var response = await client.PostAsync("/api/attendance/me/clock-in");

        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "time.inconsistent");
        Assert.Single(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Parallel_clock_in_requests_create_exactly_one_shift()
    {
        const int parallel = 10;
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);

        // Hold every request inside the provider call until all have passed the read-only pre-check,
        // so all of them race for the employee lock with a valid timestamp.
        using var barrier = new Barrier(parallel);
        Time.BeforeReturn(_ => Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(15))));

        var responses = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => client.PostAsync("/api/attendance/me/clock-in")));

        Assert.Equal(parallel, Time.Calls);
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        foreach (var rejected in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
        {
            await AssertProblemAsync(rejected, HttpStatusCode.Conflict, "attendance.already_clocked_in");
        }

        Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Single(await LedgerOfAsync(employee.Id)); // different keys: only the committed request is recorded
        DisposeAll(responses);
    }

    [Fact]
    public async Task Parallel_clock_out_requests_close_the_shift_exactly_once()
    {
        const int parallel = 10;
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);
        var shiftId = await ClockInAsync(client);

        using var barrier = new Barrier(parallel);
        Time.BeforeReturn(_ => Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(15))));

        var responses = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out")));

        var winners = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var winner = Assert.Single(winners);
        foreach (var rejected in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            await AssertProblemAsync(rejected, HttpStatusCode.Conflict, "attendance.shift_already_closed");
        }

        var persisted = Assert.Single(await ShiftsOfAsync(employee.Id));
        var winnerBody = await JsonAsync(winner);
        Assert.Equal(winnerBody.GetProperty("clockOutUtc").GetDateTime().ToUniversalTime(), persisted.ClockOutUtc);
        Assert.Equal(2, (await LedgerOfAsync(employee.Id)).Count); // one Clock In + the one committed Clock Out
        DisposeAll(responses);
    }

    [Fact]
    public async Task Clock_in_racing_deactivation_is_rejected_inside_the_transaction()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, Domain.Employees.EmployeeRole.CompanyAdmin);
        var (client, employee) = await SignInNewAsync(company);

        // The clock-in passes authentication and the pre-check, then waits in the provider call while the
        // administrator deactivates the employee (no open shift yet, so deactivation succeeds).
        var inProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Time.BeforeReturn(async ct =>
        {
            inProvider.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        });

        var clockIn = client.PostAsync("/api/attendance/me/clock-in");
        await inProvider.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using (var deactivate = await admin.PostAsync($"/api/employees/{employee.Id}/deactivate"))
        {
            Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);
        }

        release.SetResult();
        using var response = await clockIn;

        await AssertProblemAsync(response, HttpStatusCode.Forbidden, "employee.inactive");
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task Shift_across_dst_fall_back_keeps_offsets_and_utc_duration()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);
        // 2026-10-25: 03:00 CEST becomes 02:00 CET. Both instants display as 02:30 local, with different offsets.
        Time.Enqueue(Utc(2026, 10, 25, 0, 30), Utc(2026, 10, 25, 1, 30));
        var shiftId = await ClockInAsync(client);

        using var response = await client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");

        var body = await JsonAsync(response);
        Assert.Equal("2026-10-25T02:30:00+02:00", body.GetProperty("clockInZurich").GetString());
        Assert.Equal("2026-10-25T02:30:00+01:00", body.GetProperty("clockOutZurich").GetString());
        Assert.Equal(3600, body.GetProperty("durationSeconds").GetInt64());
    }

    [Fact]
    public async Task History_date_filter_uses_the_zurich_calendar_date_of_clock_in()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);
        // 23:30 UTC on 8 Dec is 00:30 on 9 Dec in Zurich.
        Time.Enqueue(Utc(2026, 12, 8, 23, 30), Utc(2026, 12, 9, 2, 0));
        var shiftId = await ClockInAsync(client);
        await ClockOutAsync(client, shiftId);

        var dec8 = await JsonAsync(await client.GetAsync("/api/attendance/me/shifts?from=2026-12-08&to=2026-12-08"));
        var dec9 = await JsonAsync(await client.GetAsync("/api/attendance/me/shifts?from=2026-12-09&to=2026-12-09"));

        Assert.Equal(0, dec8.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, dec9.GetProperty("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("/api/attendance/me/shifts?pageSize=101")]
    [InlineData("/api/attendance/me/shifts?page=0")]
    [InlineData("/api/attendance/me/shifts?from=2026-12-09&to=2026-12-08")]
    [InlineData("/api/attendance/me/shifts?to=9999-12-31")]                    // review finding: DateTime overflow (was 500)
    [InlineData("/api/attendance/me/shifts?page=2147483647&pageSize=100")]   // review finding: offset overflow (was 500)
    [InlineData("/api/attendance/me/shifts?from=not-a-date")]                // review finding: binding failure (was 500)
    public async Task Invalid_history_queries_return_validation_problem(string url)
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);

        using var response = await client.GetAsync(url);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
    }

    [Fact]
    public async Task Clock_in_requires_antiforgery_token_and_authentication()
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, employee) = await SignInNewAsync(company);

        using var withoutToken = await client.PostAsync("/api/attendance/me/clock-in", includeAntiforgeryToken: false);
        await AssertProblemAsync(withoutToken, HttpStatusCode.BadRequest, "security.antiforgery_invalid");

        using var anonymous = Factory.CreateApiClient();
        await anonymous.RefreshAntiforgeryTokenAsync();
        using var unauthenticated = await anonymous.PostAsync("/api/attendance/me/clock-in");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        Assert.Equal(0, Time.Calls);
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    private static void DisposeAll(IEnumerable<HttpResponseMessage> responses)
    {
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }
}
