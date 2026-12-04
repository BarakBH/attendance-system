using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Attendance;

public enum ShiftState
{
    NotFound,
    Open,
    Closed,
}

/// <summary>
/// Transactional attendance writes. Each mutating method runs one short transaction that locks the
/// employee row first (UPDLOCK, ROWLOCK), re-validates every invariant and then writes.
/// Implementations must not perform external I/O inside the transaction.
/// </summary>
public interface IAttendanceStore
{
    /// <summary>Read-only pre-check (no locks): does the employee currently have an open shift?</summary>
    Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    /// <summary>Read-only pre-check (no locks) of a shift owned by the employee within the company.</summary>
    Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken);

    Task<Result<WorkShift>> ClockInAsync(Guid companyId, Guid employeeId, AttendanceTimestamp clockIn, CancellationToken cancellationToken);

    Task<Result<WorkShift>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, AttendanceTimestamp clockOut, CancellationToken cancellationToken);
}

/// <summary>Tenant-scoped attendance read models.</summary>
public interface IAttendanceQueries
{
    Task<CurrentAttendanceDto> GetCurrentAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    Task<PagedResult<ShiftDto>> GetEmployeeShiftsAsync(Guid companyId, Guid employeeId, HistoryQuery query, CancellationToken cancellationToken);

    /// <summary>Company-wide history, optionally filtered by an employee that must belong to the company.</summary>
    Task<PagedResult<ShiftDto>> GetCompanyShiftsAsync(Guid companyId, Guid? employeeId, HistoryQuery query, CancellationToken cancellationToken);
}
