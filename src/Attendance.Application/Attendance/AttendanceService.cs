using Attendance.Application.Abstractions;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Attendance;

/// <summary>
/// Clock In / Clock Out use cases with durable idempotency (DECISIONS D1). Order of operations; no transaction
/// ever spans the HTTP call to the time provider:
/// <list type="number">
/// <item>Lock-free ledger lookup. A committed key is replayed (or rejected as incompatible) without calling the provider.</item>
/// <item>Lock-free state pre-check. A conflict is never answered from this check alone: the key is first resolved
///   under the employee lock, so a same-key request that committed in between is replayed, not reported as 409.</item>
/// <item>Fresh external timestamp. On failure a final ledger lookup replays a same-key request that committed meanwhile.</item>
/// <item>Locked transaction in the store: resolves the key again, re-validates all invariants, writes shift + ledger entry.</item>
/// </list>
/// Only committed successes are recorded in the ledger, so a failed attempt never blocks a retry with the same key.
/// </summary>
public sealed class AttendanceService(IAttendanceStore store, IExternalTimeSource timeSource)
{
    public async Task<Result<AttendanceMutationResult>> ClockInAsync(CurrentEmployee employee, Guid requestKey, CancellationToken cancellationToken)
    {
        var request = new KeyedRequest(employee, requestKey, AttendanceOperation.ClockIn, TargetShiftId: null);

        if (await store.FindRequestAsync(employee.CompanyId, employee.EmployeeId, requestKey, cancellationToken) is { } committed)
        {
            return await ReplayAsync(request, committed, cancellationToken);
        }

        if (await store.HasOpenShiftAsync(employee.CompanyId, employee.EmployeeId, cancellationToken))
        {
            return await ResolveConflictAsync(request, AttendanceErrors.AlreadyClockedIn, cancellationToken);
        }

        var timestamp = await timeSource.GetCurrentTimeAsync(cancellationToken);
        if (!timestamp.IsSuccess)
        {
            return await ResolveProviderFailureAsync(request, timestamp.Error, cancellationToken);
        }

        var write = await store.ClockInAsync(employee.CompanyId, employee.EmployeeId, requestKey, timestamp.Value, cancellationToken);
        return await CompleteAsync(request, write, cancellationToken);
    }

    public async Task<Result<AttendanceMutationResult>> ClockOutAsync(CurrentEmployee employee, Guid shiftId, Guid requestKey, CancellationToken cancellationToken)
    {
        var request = new KeyedRequest(employee, requestKey, AttendanceOperation.ClockOut, shiftId);

        if (await store.FindRequestAsync(employee.CompanyId, employee.EmployeeId, requestKey, cancellationToken) is { } committed)
        {
            return await ReplayAsync(request, committed, cancellationToken);
        }

        var state = await store.GetShiftStateAsync(employee.CompanyId, employee.EmployeeId, shiftId, cancellationToken);
        if (state != ShiftState.Open)
        {
            var conflict = state == ShiftState.NotFound ? AttendanceErrors.ShiftNotFound : AttendanceErrors.ShiftAlreadyClosed;
            return await ResolveConflictAsync(request, conflict, cancellationToken);
        }

        var timestamp = await timeSource.GetCurrentTimeAsync(cancellationToken);
        if (!timestamp.IsSuccess)
        {
            return await ResolveProviderFailureAsync(request, timestamp.Error, cancellationToken);
        }

        var write = await store.ClockOutAsync(employee.CompanyId, employee.EmployeeId, shiftId, requestKey, timestamp.Value, cancellationToken);
        return await CompleteAsync(request, write, cancellationToken);
    }

    /// <summary>Read-only reconciliation: the committed request for this key, if one is visible now.</summary>
    public async Task<Result<AttendanceRequestDto>> GetRequestAsync(CurrentEmployee employee, Guid requestKey, CancellationToken cancellationToken)
    {
        var record = await store.FindRequestAsync(employee.CompanyId, employee.EmployeeId, requestKey, cancellationToken);
        if (record is null)
        {
            return AttendanceErrors.RequestNotFound;
        }

        var shift = await LoadShiftAsync(employee, record.ShiftId, cancellationToken);
        return new AttendanceRequestDto(record.Operation, ShiftDto.From(shift));
    }

    /// <summary>A lock-free pre-check found a conflict: answer it only after resolving the key under the employee lock.</summary>
    private async Task<Result<AttendanceMutationResult>> ResolveConflictAsync(KeyedRequest request, DomainError conflict, CancellationToken cancellationToken)
    {
        var committed = await store.FindRequestUnderLockAsync(request.Employee.CompanyId, request.Employee.EmployeeId, request.Key, cancellationToken);
        return committed is null ? conflict : await ReplayAsync(request, committed, cancellationToken);
    }

    /// <summary>
    /// The provider failed. If a concurrent request with the same key committed meanwhile, replay it; otherwise report
    /// the failure (nothing was written). A same-key request that is still in flight may commit after this returns;
    /// a later retry with the key then replays it.
    /// </summary>
    private async Task<Result<AttendanceMutationResult>> ResolveProviderFailureAsync(KeyedRequest request, DomainError failure, CancellationToken cancellationToken)
    {
        var committed = await store.FindRequestAsync(request.Employee.CompanyId, request.Employee.EmployeeId, request.Key, cancellationToken);
        return committed is null ? failure : await ReplayAsync(request, committed, cancellationToken);
    }

    private async Task<Result<AttendanceMutationResult>> CompleteAsync(KeyedRequest request, Result<AttendanceWrite> write, CancellationToken cancellationToken)
    {
        if (!write.IsSuccess)
        {
            return write.Error;
        }

        return write.Value.Written is { } shift
            ? new AttendanceMutationResult(ShiftDto.From(shift), Replayed: false)
            : await ReplayAsync(request, write.Value.Existing!, cancellationToken);
    }

    private async Task<Result<AttendanceMutationResult>> ReplayAsync(KeyedRequest request, AttendanceRequestRecord committed, CancellationToken cancellationToken)
    {
        if (!IsCompatible(committed, request.Operation, request.TargetShiftId))
        {
            return AttendanceErrors.IdempotencyKeyReused;
        }

        var shift = await LoadShiftAsync(request.Employee, committed.ShiftId, cancellationToken);
        return new AttendanceMutationResult(ShiftDto.From(shift), Replayed: true);
    }

    /// <summary>A key may only be replayed for the same operation and, for Clock Out, the same target shift.</summary>
    internal static bool IsCompatible(AttendanceRequestRecord committed, AttendanceOperation operation, Guid? targetShiftId) =>
        committed.Operation == operation && (operation == AttendanceOperation.ClockIn || committed.ShiftId == targetShiftId);

    private async Task<WorkShift> LoadShiftAsync(CurrentEmployee employee, Guid shiftId, CancellationToken cancellationToken) =>
        await store.GetShiftAsync(employee.CompanyId, employee.EmployeeId, shiftId, cancellationToken)
        ?? throw new InvalidOperationException("A ledger entry references a shift that does not exist; the composite foreign key makes this impossible.");

    private sealed record KeyedRequest(CurrentEmployee Employee, Guid Key, AttendanceOperation Operation, Guid? TargetShiftId);
}
