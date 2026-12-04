using Attendance.Application.Abstractions;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Attendance;

/// <summary>
/// Clock In / Clock Out use cases. Order of operations (no transaction spans the HTTP call):
/// 1. cheap read-only pre-check (avoids pointless provider calls for obvious conflicts);
/// 2. fetch a fresh external timestamp — on failure nothing is persisted;
/// 3. short locked transaction in the store that re-validates all invariants and writes.
/// </summary>
public sealed class AttendanceService(IAttendanceStore store, IExternalTimeSource timeSource)
{
    public async Task<Result<ShiftDto>> ClockInAsync(CurrentEmployee employee, CancellationToken cancellationToken)
    {
        if (await store.HasOpenShiftAsync(employee.CompanyId, employee.EmployeeId, cancellationToken))
        {
            return AttendanceErrors.AlreadyClockedIn;
        }

        var timestamp = await timeSource.GetCurrentTimeAsync(cancellationToken);
        if (!timestamp.IsSuccess)
        {
            return timestamp.Error;
        }

        var result = await store.ClockInAsync(employee.CompanyId, employee.EmployeeId, timestamp.Value, cancellationToken);
        return result.IsSuccess ? ShiftDto.From(result.Value) : result.Error;
    }

    public async Task<Result<ShiftDto>> ClockOutAsync(CurrentEmployee employee, Guid shiftId, CancellationToken cancellationToken)
    {
        var state = await store.GetShiftStateAsync(employee.CompanyId, employee.EmployeeId, shiftId, cancellationToken);
        switch (state)
        {
            case ShiftState.NotFound:
                return AttendanceErrors.ShiftNotFound;
            case ShiftState.Closed:
                return AttendanceErrors.ShiftAlreadyClosed;
        }

        var timestamp = await timeSource.GetCurrentTimeAsync(cancellationToken);
        if (!timestamp.IsSuccess)
        {
            return timestamp.Error;
        }

        var result = await store.ClockOutAsync(employee.CompanyId, employee.EmployeeId, shiftId, timestamp.Value, cancellationToken);
        return result.IsSuccess ? ShiftDto.From(result.Value) : result.Error;
    }
}
