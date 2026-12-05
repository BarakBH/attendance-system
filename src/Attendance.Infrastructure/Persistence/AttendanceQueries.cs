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
    /// One parameterised, tenant-scoped aggregate over all matching shifts (D16). Durations are summed in SQL Server as
    /// exact microsecond differences of the UTC instants (DATEDIFF_BIG, bigint) and rounded down to seconds once, here.
    /// </summary>
    public async Task<AttendanceSummaryDto> GetCompanySummaryAsync(Guid companyId, Guid? employeeId, SummaryQuery query, CancellationToken cancellationToken)
    {
        var (startUtc, endUtc) = query.UtcBounds();
        var rows = employeeId is { } id
            ? db.Database.SqlQuery<SummaryRow>($"""
                SELECT s.EmployeeId, e.FirstName, e.LastName, e.IsActive,
                       CAST(COUNT(s.ClockOutUtc) AS int) AS ClosedShifts,
                       CAST(SUM(CASE WHEN s.ClockOutUtc IS NULL THEN 1 ELSE 0 END) AS int) AS OpenShifts,
                       COALESCE(SUM(DATEDIFF_BIG(microsecond, s.ClockInUtc, s.ClockOutUtc)), CAST(0 AS bigint)) AS WorkedMicroseconds
                FROM WorkShifts AS s
                INNER JOIN Employees AS e ON e.CompanyId = s.CompanyId AND e.Id = s.EmployeeId
                WHERE s.CompanyId = {companyId} AND s.EmployeeId = {id} AND s.ClockInUtc >= {startUtc} AND s.ClockInUtc < {endUtc}
                GROUP BY s.EmployeeId, e.FirstName, e.LastName, e.IsActive
                """)
            : db.Database.SqlQuery<SummaryRow>($"""
                SELECT s.EmployeeId, e.FirstName, e.LastName, e.IsActive,
                       CAST(COUNT(s.ClockOutUtc) AS int) AS ClosedShifts,
                       CAST(SUM(CASE WHEN s.ClockOutUtc IS NULL THEN 1 ELSE 0 END) AS int) AS OpenShifts,
                       COALESCE(SUM(DATEDIFF_BIG(microsecond, s.ClockInUtc, s.ClockOutUtc)), CAST(0 AS bigint)) AS WorkedMicroseconds
                FROM WorkShifts AS s
                INNER JOIN Employees AS e ON e.CompanyId = s.CompanyId AND e.Id = s.EmployeeId
                WHERE s.CompanyId = {companyId} AND s.ClockInUtc >= {startUtc} AND s.ClockInUtc < {endUtc}
                GROUP BY s.EmployeeId, e.FirstName, e.LastName, e.IsActive
                """);

        var list = (await rows.ToListAsync(cancellationToken))
            .OrderBy(r => r.LastName, StringComparer.CurrentCulture).ThenBy(r => r.FirstName, StringComparer.CurrentCulture).ThenBy(r => r.EmployeeId)
            .ToList();

        var employees = list
            .Select(r => new EmployeeSummaryDto(r.EmployeeId, $"{r.FirstName} {r.LastName}", r.IsActive, r.ClosedShifts, r.OpenShifts, ToSeconds(r.WorkedMicroseconds)))
            .ToList();
        var totals = new SummaryTotalsDto(
            list.Count,
            list.Sum(r => r.ClosedShifts),
            list.Sum(r => r.OpenShifts),
            ToSeconds(list.Sum(r => r.WorkedMicroseconds))); // exact total, rounded once (not a sum of rounded values)

        return new AttendanceSummaryDto(query.From, query.To, employees, totals);
    }

    private static long ToSeconds(long microseconds) => microseconds / 1_000_000; // durations are non-negative: floor

    /// <summary>Unmapped result row of the summary query.</summary>
    internal sealed class SummaryRow
    {
        public Guid EmployeeId { get; init; }

        public string FirstName { get; init; } = string.Empty;

        public string LastName { get; init; } = string.Empty;

        public bool IsActive { get; init; }

        public int ClosedShifts { get; init; }

        public int OpenShifts { get; init; }

        public long WorkedMicroseconds { get; init; }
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
