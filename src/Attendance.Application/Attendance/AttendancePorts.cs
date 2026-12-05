using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Attendance;

public enum ShiftState
{
    NotFound,
    Open,
    Closed,
}

/// <summary>Attendance mutation recorded in the request ledger (values are persisted; do not renumber).</summary>
public enum AttendanceOperation : byte
{
    ClockIn = 1,
    ClockOut = 2,
}

/// <summary>A committed ledger entry: the operation an idempotency key performed and the shift it affected.</summary>
public sealed record AttendanceRequestRecord(AttendanceOperation Operation, Guid ShiftId);

/// <summary>
/// Result of a locked attendance write: either the shift that was written in this transaction, or the ledger
/// entry of a request with the same key that had already committed (nothing was written).
/// </summary>
public sealed record AttendanceWrite(WorkShift? Written, AttendanceRequestRecord? Existing)
{
    public static AttendanceWrite Recorded(WorkShift shift) => new(shift, null);

    public static AttendanceWrite AlreadyCommitted(AttendanceRequestRecord existing) => new(null, existing);
}

/// <summary>
/// Transactional attendance writes and the idempotency ledger. Each mutating method runs one short transaction
/// that locks the employee row first (UPDLOCK, ROWLOCK), resolves the request key, re-validates every invariant
/// and then writes the shift together with its ledger entry. Implementations must not perform external I/O
/// inside a transaction.
/// </summary>
public interface IAttendanceStore
{
    /// <summary>Read-only ledger lookup (no locks). Rows are only ever inserted under the employee lock.</summary>
    Task<AttendanceRequestRecord?> FindRequestAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken);

    /// <summary>
    /// Authoritative ledger lookup: takes the employee lock first, so every same-key request that has committed
    /// is visible. Used before answering a conflict found by a lock-free pre-check.
    /// </summary>
    Task<AttendanceRequestRecord?> FindRequestUnderLockAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken);

    /// <summary>Read-only pre-check (no locks): does the employee currently have an open shift?</summary>
    Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    /// <summary>Read-only pre-check (no locks) of a shift owned by the employee within the company.</summary>
    Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken);

    /// <summary>Current state of a shift owned by the employee (used to answer replays).</summary>
    Task<WorkShift?> GetShiftAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken);

    Task<Result<AttendanceWrite>> ClockInAsync(Guid companyId, Guid employeeId, Guid requestKey, AttendanceTimestamp clockIn, CancellationToken cancellationToken);

    Task<Result<AttendanceWrite>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, Guid requestKey, AttendanceTimestamp clockOut, CancellationToken cancellationToken);
}

/// <summary>Tenant-scoped attendance read models.</summary>
public interface IAttendanceQueries
{
    Task<CurrentAttendanceDto> GetCurrentAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    Task<PagedResult<ShiftDto>> GetEmployeeShiftsAsync(Guid companyId, Guid employeeId, HistoryQuery query, CancellationToken cancellationToken);

    /// <summary>Company-wide history, optionally filtered by an employee that must belong to the company.</summary>
    Task<PagedResult<ShiftDto>> GetCompanyShiftsAsync(Guid companyId, Guid? employeeId, HistoryQuery query, CancellationToken cancellationToken);

    /// <summary>Server-side totals over all matching shifts of the company (D16), independent of history pagination.</summary>
    Task<AttendanceSummaryDto> GetCompanySummaryAsync(Guid companyId, Guid? employeeId, SummaryQuery query, CancellationToken cancellationToken);
}
