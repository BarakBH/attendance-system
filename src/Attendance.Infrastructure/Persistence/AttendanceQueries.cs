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
