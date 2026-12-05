using Attendance.Application.Attendance;
using Attendance.Domain.Attendance;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Infrastructure.Persistence;

/// <summary>Tenant-scoped read models. Every query is filtered by the caller's company id.</summary>
internal sealed class AttendanceQueries(AttendanceDbContext db) : IAttendanceQueries
{
    public async Task<CurrentAttendanceDto> GetCurrentAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken)
    {
        var open = await db.WorkShifts.AsNoTracking()
            .Where(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc == null)
            .SingleOrDefaultAsync(cancellationToken);

        return open is null
            ? new CurrentAttendanceDto(AttendanceStatus.ClockedOut, null)
            : new CurrentAttendanceDto(AttendanceStatus.ClockedIn, ShiftDto.From(open));
    }

    public Task<PagedResult<ShiftDto>> GetEmployeeShiftsAsync(Guid companyId, Guid employeeId, HistoryQuery query, CancellationToken cancellationToken) =>
        GetPageAsync(db.WorkShifts.AsNoTracking().Where(s => s.CompanyId == companyId && s.EmployeeId == employeeId), query, includeNames: false, cancellationToken);

    public Task<PagedResult<ShiftDto>> GetCompanyShiftsAsync(Guid companyId, Guid? employeeId, HistoryQuery query, CancellationToken cancellationToken)
    {
        var shifts = db.WorkShifts.AsNoTracking().Where(s => s.CompanyId == companyId);
        if (employeeId is { } id)
        {
            shifts = shifts.Where(s => s.EmployeeId == id);
        }

        return GetPageAsync(shifts, query, includeNames: true, cancellationToken);
    }

    /// <summary>
    /// One parameterised, tenant-scoped aggregate over all matching shifts (D16). Each closed shift contributes its exact
    /// duration in 100 ns ticks (the datetime2(7) resolution); the sum is rounded down to whole seconds once, here.
    /// DATEDIFF counts unit boundaries rather than elapsed time, so a single DATEDIFF_BIG(microsecond) would turn
    /// 08:00:00.0000001 → 08:00:01.0000000 (9,999,999 ticks) into 1,000,000 µs. Instead the duration is whole UTC days
    /// (an exact date difference) plus the difference of the two time-of-day tick counts. Each time-of-day count is
    /// DATEDIFF_BIG(nanosecond) from that day's midnight: at most 8.64e13, exact because datetime2(7) values are whole
    /// multiples of 100 ns, and never at risk of overflow. The largest representable single duration (about 3.65 million
    /// days) is about 3.2e18 ticks, within bigint (9.2e18).
    /// </summary>
    public async Task<AttendanceSummaryDto> GetCompanySummaryAsync(Guid companyId, Guid? employeeId, SummaryQuery query, CancellationToken cancellationToken)
    {
        var (startUtc, endUtc) = query.UtcBounds();
        var rows = employeeId is { } id
            ? db.Database.SqlQuery<SummaryRow>($"""
                SELECT s.EmployeeId, e.FirstName, e.LastName, e.IsActive,
                       CAST(COUNT(s.ClockOutUtc) AS int) AS ClosedShifts,
                       CAST(SUM(CASE WHEN s.ClockOutUtc IS NULL THEN 1 ELSE 0 END) AS int) AS OpenShifts,
                       COALESCE(SUM(
                           CAST(DATEDIFF(day, CAST(s.ClockInUtc AS date), CAST(s.ClockOutUtc AS date)) AS bigint) * CAST(864000000000 AS bigint) -- ticks per day; a bare literal would be numeric(12,0)
                           + DATEDIFF_BIG(nanosecond, CAST(CAST(s.ClockOutUtc AS date) AS datetime2(7)), s.ClockOutUtc) / 100
                           - DATEDIFF_BIG(nanosecond, CAST(CAST(s.ClockInUtc AS date) AS datetime2(7)), s.ClockInUtc) / 100),
                       CAST(0 AS bigint)) AS WorkedTicks
                FROM WorkShifts AS s
                INNER JOIN Employees AS e ON e.CompanyId = s.CompanyId AND e.Id = s.EmployeeId
                WHERE s.CompanyId = {companyId} AND s.EmployeeId = {id} AND s.ClockInUtc >= {startUtc} AND s.ClockInUtc < {endUtc}
                GROUP BY s.EmployeeId, e.FirstName, e.LastName, e.IsActive
                """)
            : db.Database.SqlQuery<SummaryRow>($"""
                SELECT s.EmployeeId, e.FirstName, e.LastName, e.IsActive,
                       CAST(COUNT(s.ClockOutUtc) AS int) AS ClosedShifts,
                       CAST(SUM(CASE WHEN s.ClockOutUtc IS NULL THEN 1 ELSE 0 END) AS int) AS OpenShifts,
                       COALESCE(SUM(
                           CAST(DATEDIFF(day, CAST(s.ClockInUtc AS date), CAST(s.ClockOutUtc AS date)) AS bigint) * CAST(864000000000 AS bigint) -- ticks per day; a bare literal would be numeric(12,0)
                           + DATEDIFF_BIG(nanosecond, CAST(CAST(s.ClockOutUtc AS date) AS datetime2(7)), s.ClockOutUtc) / 100
                           - DATEDIFF_BIG(nanosecond, CAST(CAST(s.ClockInUtc AS date) AS datetime2(7)), s.ClockInUtc) / 100),
                       CAST(0 AS bigint)) AS WorkedTicks
                FROM WorkShifts AS s
                INNER JOIN Employees AS e ON e.CompanyId = s.CompanyId AND e.Id = s.EmployeeId
                WHERE s.CompanyId = {companyId} AND s.ClockInUtc >= {startUtc} AND s.ClockInUtc < {endUtc}
                GROUP BY s.EmployeeId, e.FirstName, e.LastName, e.IsActive
                """);

        var list = (await rows.ToListAsync(cancellationToken))
            .OrderBy(r => r.LastName, StringComparer.CurrentCulture).ThenBy(r => r.FirstName, StringComparer.CurrentCulture).ThenBy(r => r.EmployeeId)
            .ToList();

        var employees = list
            .Select(r => new EmployeeSummaryDto(r.EmployeeId, $"{r.FirstName} {r.LastName}", r.IsActive, r.ClosedShifts, r.OpenShifts, ToSeconds(r.WorkedTicks)))
            .ToList();
        var totals = new SummaryTotalsDto(
            list.Count,
            list.Sum(r => r.ClosedShifts),
            list.Sum(r => r.OpenShifts),
            ToSeconds(list.Sum(r => r.WorkedTicks))); // exact total in ticks, rounded once (not a sum of rounded values)

        return new AttendanceSummaryDto(query.From, query.To, employees, totals);
    }

    private static long ToSeconds(long ticks) => ticks / TimeSpan.TicksPerSecond; // durations are non-negative: floor

    /// <summary>Unmapped result row of the summary query.</summary>
    internal sealed class SummaryRow
    {
        public Guid EmployeeId { get; init; }

        public string FirstName { get; init; } = string.Empty;

        public string LastName { get; init; } = string.Empty;

        public bool IsActive { get; init; }

        public int ClosedShifts { get; init; }

        public int OpenShifts { get; init; }

        public long WorkedTicks { get; init; }
    }

    private async Task<PagedResult<ShiftDto>> GetPageAsync(IQueryable<WorkShift> shifts, HistoryQuery query, bool includeNames, CancellationToken cancellationToken)
    {
        var (startUtc, endUtc) = query.UtcBounds();
        if (startUtc is { } start)
        {
            shifts = shifts.Where(s => s.ClockInUtc >= start);
        }

        if (endUtc is { } end)
        {
            shifts = shifts.Where(s => s.ClockInUtc < end);
        }

        var total = await shifts.CountAsync(cancellationToken);

        // Deterministic ordering: newest clock-in first, id as tie-breaker.
        var rows = await (
                from s in shifts
                join e in db.Employees on new { s.CompanyId, Id = s.EmployeeId } equals new { e.CompanyId, e.Id }
                orderby s.ClockInUtc descending, s.Id descending
                select new { s.Id, s.EmployeeId, e.FirstName, e.LastName, s.ClockInUtc, s.ClockOutUtc, s.ClockInSource })
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var items = rows
            .Select(r => ShiftDto.Create(r.Id, r.EmployeeId, includeNames ? $"{r.FirstName} {r.LastName}" : null, r.ClockInUtc, r.ClockOutUtc, r.ClockInSource))
            .ToList();

        return new PagedResult<ShiftDto>(items, query.Page, query.PageSize, total);
    }
}
