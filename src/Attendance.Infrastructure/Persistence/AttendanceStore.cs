using System.Data;
using Attendance.Application.Attendance;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Attendance.Infrastructure.Persistence;

/// <summary>
/// SQL Server implementation of the attendance write path and its idempotency ledger. Every mutation:
/// opens a short READ COMMITTED transaction → locks the employee row (UPDLOCK, ROWLOCK) → resolves the request key →
/// re-validates active state, open-shift state and chronology → writes the shift and its ledger entry in one
/// SaveChanges → commits. No external I/O happens inside. Database constraints (ledger primary key and composite
/// ownership FK, filtered unique open-shift index, check constraints, rowversion) are the backstop.
/// </summary>
internal sealed class AttendanceStore(AttendanceDbContext db, ILogger<AttendanceStore> logger) : IAttendanceStore
{
    /// <summary>Query tag on the lock-free pre-checks (visible in SQL traces; used by a race test to pause between steps).</summary>
    public const string PreCheckTag = "attendance.precheck";

    public Task<AttendanceRequestRecord?> FindRequestAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken) =>
        RequestQuery(companyId, employeeId, requestKey).SingleOrDefaultAsync(cancellationToken);

    public async Task<AttendanceRequestRecord?> FindRequestUnderLockAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            if (await LockEmployeeAsync(db, companyId, employeeId, cancellationToken) is null)
            {
                return null;
            }

            var record = await RequestQuery(companyId, employeeId, requestKey).SingleOrDefaultAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return record;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        db.WorkShifts.AsNoTracking()
            .TagWith(PreCheckTag)
            .AnyAsync(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc == null, cancellationToken);

    public async Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken)
    {
        var shift = await db.WorkShifts.AsNoTracking()
            .TagWith(PreCheckTag)
            .Where(s => s.Id == shiftId && s.EmployeeId == employeeId && s.CompanyId == companyId)
            .Select(s => new { IsOpen = s.ClockOutUtc == null })
            .SingleOrDefaultAsync(cancellationToken);

        return shift is null ? ShiftState.NotFound : shift.IsOpen ? ShiftState.Open : ShiftState.Closed;
    }

    public Task<WorkShift?> GetShiftAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken) =>
        db.WorkShifts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == shiftId && s.EmployeeId == employeeId && s.CompanyId == companyId, cancellationToken);

    public async Task<Result<AttendanceWrite>> ClockInAsync(Guid companyId, Guid employeeId, Guid requestKey, AttendanceTimestamp clockIn, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            var employee = await LockEmployeeAsync(db, companyId, employeeId, cancellationToken);
            if (employee is null)
            {
                return EmployeeErrors.NotFound;
            }

            if (!employee.IsActive)
            {
                return EmployeeErrors.Inactive;
            }

            // Authoritative key resolution: ledger rows are only inserted while this lock is held.
            if (await RequestQuery(companyId, employeeId, requestKey).SingleOrDefaultAsync(cancellationToken) is { } committed)
            {
                return AttendanceWrite.AlreadyCommitted(committed);
            }

            if (await db.WorkShifts.AnyAsync(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc == null, cancellationToken))
            {
                return AttendanceErrors.AlreadyClockedIn;
            }

            var lastClockOut = await db.WorkShifts
                .Where(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc != null)
                .MaxAsync(s => s.ClockOutUtc, cancellationToken);

            var opened = WorkShift.Open(companyId, employeeId, clockIn, lastClockOut);
            if (!opened.IsSuccess)
            {
                logger.LogWarning("Clock-in rejected: provider instant {Instant:O} precedes previous clock-out {LastClockOut:O}", clockIn.UtcInstant, lastClockOut);
                return opened.Error;
            }

            db.WorkShifts.Add(opened.Value);
            db.AttendanceRequests.Add(new AttendanceRequest(companyId, employeeId, requestKey, AttendanceOperation.ClockIn, opened.Value.Id));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return AttendanceWrite.Recorded(opened.Value);
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueViolation(ex))
        {
            // Backstop (the lock protocol makes this unreachable in practice): the open-shift index or the ledger
            // identity was violated by a concurrent commit. The transaction has already been rolled back.
            var fallback = SqlServerErrors.IsUniqueViolation(ex, WorkShiftConfiguration.OpenShiftIndexName)
                ? AttendanceErrors.AlreadyClockedIn
                : AttendanceErrors.ConcurrentModification;
            return await RecoverAsync(companyId, employeeId, requestKey, fallback, cancellationToken);
        }
        catch (Exception ex) when (SqlServerErrors.IsDeadlock(ex))
        {
            logger.LogWarning("Clock-in chosen as deadlock victim; not retried with the already-fetched timestamp");
            return await RecoverAsync(companyId, employeeId, requestKey, AttendanceErrors.ConcurrentModification, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<Result<AttendanceWrite>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, Guid requestKey, AttendanceTimestamp clockOut, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            var employee = await LockEmployeeAsync(db, companyId, employeeId, cancellationToken);
            if (employee is null)
            {
                return EmployeeErrors.NotFound;
            }

            if (!employee.IsActive)
            {
                return EmployeeErrors.Inactive;
            }

            if (await RequestQuery(companyId, employeeId, requestKey).SingleOrDefaultAsync(cancellationToken) is { } committed)
            {
                return AttendanceWrite.AlreadyCommitted(committed);
            }

            var shift = await db.WorkShifts.SingleOrDefaultAsync(
                s => s.Id == shiftId && s.EmployeeId == employeeId && s.CompanyId == companyId, cancellationToken);
            if (shift is null)
            {
                return AttendanceErrors.ShiftNotFound;
            }

            var closed = shift.Close(clockOut);
            if (!closed.IsSuccess)
            {
                if (closed.Error == AttendanceErrors.InconsistentTime)
                {
                    logger.LogWarning("Clock-out rejected: provider instant {Instant:O} precedes clock-in {ClockIn:O}", clockOut.UtcInstant, shift.ClockInUtc);
                }

                return closed.Error;
            }

            // UPDATE ... WHERE Id = @id AND RowVersion = @original, plus the ledger INSERT, in one batch and one transaction.
            db.AttendanceRequests.Add(new AttendanceRequest(companyId, employeeId, requestKey, AttendanceOperation.ClockOut, shiftId));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return AttendanceWrite.Recorded(shift);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await RecoverAsync(companyId, employeeId, requestKey, AttendanceErrors.ConcurrentModification, cancellationToken);
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueViolation(ex))
        {
            var fallback = SqlServerErrors.IsUniqueViolation(ex, AttendanceRequestConfiguration.ShiftOperationIndexName)
                ? AttendanceErrors.ShiftAlreadyClosed
                : AttendanceErrors.ConcurrentModification;
            return await RecoverAsync(companyId, employeeId, requestKey, fallback, cancellationToken);
        }
        catch (Exception ex) when (SqlServerErrors.IsDeadlock(ex))
        {
            logger.LogWarning("Clock-out chosen as deadlock victim; not retried with the already-fetched timestamp");
            return await RecoverAsync(companyId, employeeId, requestKey, AttendanceErrors.ConcurrentModification, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Takes an update lock on the employee row for the rest of the transaction. All attendance mutations, key
    /// resolution under lock and deactivation lock this row first, so they serialize per employee in a consistent order.
    /// </summary>
    internal static Task<Employee?> LockEmployeeAsync(AttendanceDbContext db, Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        db.Employees
            .FromSql($"SELECT * FROM [Employees] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {employeeId} AND [CompanyId] = {companyId}")
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Called after a failed write. The transaction was disposed (rolled back) when the try block was left, so the
    /// context is reset before a fresh lookup: if a same-key request committed, it is replayed instead of the error.
    /// </summary>
    private async Task<Result<AttendanceWrite>> RecoverAsync(Guid companyId, Guid employeeId, Guid requestKey, DomainError fallback, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var committed = await RequestQuery(companyId, employeeId, requestKey).SingleOrDefaultAsync(cancellationToken);
        return committed is null ? fallback : AttendanceWrite.AlreadyCommitted(committed);
    }

    private IQueryable<AttendanceRequestRecord> RequestQuery(Guid companyId, Guid employeeId, Guid requestKey) =>
        db.AttendanceRequests.AsNoTracking()
            .Where(r => r.CompanyId == companyId && r.EmployeeId == employeeId && r.RequestKey == requestKey)
            .Select(r => new AttendanceRequestRecord(r.Operation, r.ShiftId));
}
