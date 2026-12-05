using System.Net;
using System.Text.Json;
using Attendance.Domain.Employees;
using Attendance.IntegrationTests.Infrastructure;

namespace Attendance.IntegrationTests;

/// <summary>
/// D16: administrator summary. Shifts are recorded through the real Clock In / Clock Out endpoints with exact instants
/// from the fake provider; totals are read from GET /api/attendance/summary.
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
public sealed class AttendanceSummaryTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task Totals_cover_all_matching_closed_shifts_count_open_shifts_and_include_inactive_employees()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(companyId, EmployeeRole.CompanyAdmin);
        var (anna, annaEmployee) = await SignInNewAsync(companyId);
        var (luca, lucaEmployee) = await SignInNewAsync(companyId);

        // 25 closed shifts of 1 h 30 min each (more than any history page), then one open shift.
        for (var day = 1; day <= 25; day++)
        {
            await RecordShiftAsync(anna, Utc(2026, 6, day, 6, 0), Utc(2026, 6, day, 7, 30));
        }

        await RecordShiftAsync(anna, Utc(2026, 6, 26, 6, 0), clockOutUtc: null);
        await RecordShiftAsync(luca, Utc(2026, 6, 3, 8, 0), Utc(2026, 6, 3, 16, 0));
        await Factory.DeactivateInDatabaseAsync(lucaEmployee.Id); // history is kept and still reported

        var summary = await SummaryAsync(admin, "2026-06-01", "2026-06-30");

        var employees = summary.GetProperty("employees").EnumerateArray().ToDictionary(e => e.GetProperty("employeeId").GetGuid());
        Assert.Equal(2, employees.Count);
        AssertRow(employees[annaEmployee.Id], closed: 25, open: 1, worked: 25 * 5400, active: true);
        AssertRow(employees[lucaEmployee.Id], closed: 1, open: 0, worked: 8 * 3600, active: false);
        AssertTotals(summary, employeeCount: 2, closed: 26, open: 1, worked: 25 * 5400 + 8 * 3600);

        // Independent of history pagination: the first history page shows only 5 of the 26 shifts in range.
        using var page = await admin.GetAsync($"/api/attendance/shifts?employeeId={annaEmployee.Id}&from=2026-06-01&to=2026-06-30&page=1&pageSize=5");
        var history = await JsonAsync(page);
        Assert.Equal(5, history.GetProperty("items").GetArrayLength());
        Assert.Equal(26, history.GetProperty("totalCount").GetInt32());

        // Employee filter.
        var single = await SummaryAsync(admin, "2026-06-01", "2026-06-30", lucaEmployee.Id);
        AssertTotals(single, employeeCount: 1, closed: 1, open: 0, worked: 8 * 3600);
    }

    [Fact]
    public async Task Overnight_shift_counts_fully_on_its_zurich_clock_in_date()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(companyId, EmployeeRole.CompanyAdmin);
        var (night, _) = await SignInNewAsync(companyId);

        // 10 March 2026, 22:00 Zurich (+01:00) to 11 March, 06:00 Zurich: 8 h.
        await RecordShiftAsync(night, Utc(2026, 3, 10, 21, 0), Utc(2026, 3, 11, 5, 0));

        AssertTotals(await SummaryAsync(admin, "2026-03-10", "2026-03-10"), employeeCount: 1, closed: 1, open: 0, worked: 8 * 3600);
        AssertTotals(await SummaryAsync(admin, "2026-03-11", "2026-03-11"), employeeCount: 0, closed: 0, open: 0, worked: 0);
    }

    [Fact]
    public async Task Shift_across_dst_fall_back_uses_the_exact_utc_duration()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(companyId, EmployeeRole.CompanyAdmin);
        var (employee, _) = await SignInNewAsync(companyId);

        // 25 October 2026: 00:30 Zurich (+02:00) to 02:30 Zurich (+01:00, after the clocks went back): 3 h, not 2 h.
        await RecordShiftAsync(employee, Utc(2026, 10, 24, 22, 30), Utc(2026, 10, 25, 1, 30));

        AssertTotals(await SummaryAsync(admin, "2026-10-25", "2026-10-25"), employeeCount: 1, closed: 1, open: 0, worked: 3 * 3600);
    }

    [Fact]
    public async Task Sub_second_durations_are_summed_exactly_and_rounded_down_once()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(companyId, EmployeeRole.CompanyAdmin);
        var (employee, _) = await SignInNewAsync(companyId);

        // Three shifts of 0.4 s (each shows 0 s in the history): 1.2 s in total, reported as 1 s.
        for (var i = 0; i < 3; i++)
        {
            var start = Utc(2026, 5, 4, 7, 0).AddMinutes(i);
            await RecordShiftAsync(employee, start, start.AddMilliseconds(400));
        }

        AssertTotals(await SummaryAsync(admin, "2026-05-04", "2026-05-04"), employeeCount: 1, closed: 3, open: 0, worked: 1);

        // Next day: 1 h minus one microsecond is reported as 3599 s (rounded down, never up).
        var longStart = Utc(2026, 5, 5, 8, 0);
        await RecordShiftAsync(employee, longStart, longStart.AddHours(1).AddTicks(-10));
        AssertTotals(await SummaryAsync(admin, "2026-05-05", "2026-05-05"), employeeCount: 1, closed: 1, open: 0, worked: 3599);

        // Both days together: 1.2 s + 3599.999999 s = 3601.199999 s, rounded once to 3601 s (a sum of rounded rows gives 3599).
        AssertTotals(await SummaryAsync(admin, "2026-05-04", "2026-05-05"), employeeCount: 1, closed: 4, open: 0, worked: 3601);
    }

    [Fact]
    public async Task Durations_are_exact_to_the_100_ns_tick_not_counted_as_microsecond_boundaries()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(companyId, EmployeeRole.CompanyAdmin);
        var (employee, _) = await SignInNewAsync(companyId);
        var almostOneSecond = TimeSpan.FromTicks(TimeSpan.TicksPerSecond - 1); // 0.9999999 s

        // 08:00:00.0000001 → 08:00:01.0000000 is 0.9999999 s: 0 whole seconds (microsecond boundaries would count 1 s).
        var start = Utc(2026, 5, 11, 8, 0).AddTicks(1);
        await RecordShiftAsync(employee, start, start + almostOneSecond);
        AssertTotals(await SummaryAsync(admin, "2026-05-11", "2026-05-11"), employeeCount: 1, closed: 1, open: 0, worked: 0);

        // Ten such shifts: 9.999999 s in total, rounded down once to 9 s (boundary counting would give 10 s).
        for (var i = 0; i < 10; i++)
        {
            var s = Utc(2026, 5, 12, 7, 0).AddMinutes(i).AddTicks(1);
            await RecordShiftAsync(employee, s, s + almostOneSecond);
        }

        AssertTotals(await SummaryAsync(admin, "2026-05-12", "2026-05-12"), employeeCount: 1, closed: 10, open: 0, worked: 9);

        // The same 0.9999999 s across UTC midnight (Zurich date 14 May): exercises the day part of the calculation.
        var beforeMidnight = new DateTime(2026, 5, 13, 23, 59, 59, DateTimeKind.Utc).AddTicks(1);
        await RecordShiftAsync(employee, beforeMidnight, beforeMidnight + almostOneSecond);
        AssertTotals(await SummaryAsync(admin, "2026-05-14", "2026-05-14"), employeeCount: 1, closed: 1, open: 0, worked: 0);

        // All twelve: 11.9999988 s → 11 s (boundary counting would give 12 s).
        AssertTotals(await SummaryAsync(admin, "2026-05-11", "2026-05-14"), employeeCount: 1, closed: 12, open: 0, worked: 11);
    }

    [Fact]
    public async Task Summary_is_tenant_scoped_and_other_companies_employees_are_not_found()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var (adminA, _) = await SignInNewAsync(companyA, EmployeeRole.CompanyAdmin);
        var (employeeB, employeeBRecord) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        await RecordShiftAsync(employeeB, Utc(2026, 7, 1, 6, 0), Utc(2026, 7, 1, 14, 0));

        var summary = await SummaryAsync(adminA, "2026-07-01", "2026-07-01");
        Assert.Empty(summary.GetProperty("employees").EnumerateArray());
        AssertTotals(summary, employeeCount: 0, closed: 0, open: 0, worked: 0);

        using var cross = await adminA.GetAsync($"/api/attendance/summary?from=2026-07-01&to=2026-07-01&employeeId={employeeBRecord.Id}");
        await AssertProblemAsync(cross, HttpStatusCode.NotFound, "employee.not_found");
    }

    [Theory]
    [InlineData("from=2026-01-01")]                    // 'to' missing
    [InlineData("to=2026-01-01")]                      // 'from' missing
    [InlineData("from=2026-02-01&to=2026-01-31")]      // reversed
    [InlineData("from=2026-01-01&to=2027-01-02")]      // 367 days
    [InlineData("from=1999-12-31&to=2000-01-01")]      // outside the supported dates
    [InlineData("from=2026-13-01&to=2026-12-31")]      // unparseable
    public async Task Invalid_ranges_are_rejected(string queryString)
    {
        var (admin, _) = await SignInNewAsync(await Factory.CreateCompanyAsync(), EmployeeRole.CompanyAdmin);

        using var response = await admin.GetAsync($"/api/attendance/summary?{queryString}");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
    }

    [Fact]
    public async Task A_full_366_day_range_is_accepted()
    {
        var (admin, _) = await SignInNewAsync(await Factory.CreateCompanyAsync(), EmployeeRole.CompanyAdmin);

        AssertTotals(await SummaryAsync(admin, "2028-01-01", "2028-12-31"), employeeCount: 0, closed: 0, open: 0, worked: 0);
    }

    [Fact]
    public async Task Only_administrators_can_read_the_summary()
    {
        var companyId = await Factory.CreateCompanyAsync();
        var (employee, _) = await SignInNewAsync(companyId);

        using var forbidden = await employee.GetAsync("/api/attendance/summary?from=2026-01-01&to=2026-01-31");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var anonymous = await Factory.CreateApiClient().GetAsync("/api/attendance/summary?from=2026-01-01&to=2026-01-31");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    private async Task RecordShiftAsync(ApiClient client, DateTime clockInUtc, DateTime? clockOutUtc)
    {
        Time.Enqueue(clockInUtc);
        var shiftId = await ClockInAsync(client);
        if (clockOutUtc is { } end)
        {
            Time.Enqueue(end);
            await ClockOutAsync(client, shiftId);
        }
    }

    private static async Task<JsonElement> SummaryAsync(ApiClient admin, string from, string to, Guid? employeeId = null)
    {
        var url = $"/api/attendance/summary?from={from}&to={to}" + (employeeId is { } id ? $"&employeeId={id}" : string.Empty);
        using var response = await admin.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal(from, json.GetProperty("from").GetString());
        Assert.Equal(to, json.GetProperty("to").GetString());
        return json;
    }

    private static void AssertRow(JsonElement row, int closed, int open, long worked, bool active)
    {
        Assert.Equal(closed, row.GetProperty("closedShifts").GetInt32());
        Assert.Equal(open, row.GetProperty("openShifts").GetInt32());
        Assert.Equal(worked, row.GetProperty("workedSeconds").GetInt64());
        Assert.Equal(active, row.GetProperty("isActive").GetBoolean());
        Assert.Equal("Test User", row.GetProperty("employeeName").GetString());
    }

    private static void AssertTotals(JsonElement summary, int employeeCount, int closed, int open, long worked)
    {
        var totals = summary.GetProperty("totals");
        Assert.Equal(employeeCount, totals.GetProperty("employees").GetInt32());
        Assert.Equal(closed, totals.GetProperty("closedShifts").GetInt32());
        Assert.Equal(open, totals.GetProperty("openShifts").GetInt32());
        Assert.Equal(worked, totals.GetProperty("workedSeconds").GetInt64());
        Assert.Equal(employeeCount, summary.GetProperty("employees").GetArrayLength());
    }
}
