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
/// SQL Server implementation of the attendance write path. Every mutation:
/// opens a short READ COMMITTED transaction → locks the employee row (UPDLOCK, ROWLOCK) → re-validates
/// active state, open-shift state and chronology → writes → commits. No external I/O happens inside.
/// Database constraints (filtered unique index, composite FK, check constraints, rowversion) are the backstop.
/// </summary>
internal sealed class AttendanceStore(AttendanceDbContext db, ILogger<AttendanceStore> logger) : IAttendanceStore
{
    public Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        db.WorkShifts.AsNoTracking().AnyAsync(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc == null, cancellationToken);

    public async Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken)
    {
        var shift = await db.WorkShifts.AsNoTracking()
            .Where(s => s.Id == shiftId && s.EmployeeId == employeeId && s.CompanyId == companyId)
            .Select(s => new { IsOpen = s.ClockOutUtc == null })
            .SingleOrDefaultAsync(cancellationToken);

        return shift is null ? ShiftState.NotFound : shift.IsOpen ? ShiftState.Open : ShiftState.Closed;
    }

    public async Task<Result<WorkShift>> ClockInAsync(Guid companyId, Guid employeeId, AttendanceTimestamp clockIn, CancellationToken cancellationToken)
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

            if (await db.WorkShifts.AnyAsync(s => s.EmployeeId == employeeId && s.ClockOutUtc == null, cancellationToken))
            {
                return AttendanceErrors.AlreadyClockedIn;
            }

            var lastClockOut = await db.WorkShifts
                .Where(s => s.EmployeeId == employeeId && s.ClockOutUtc != null)
                .MaxAsync(s => s.ClockOutUtc, cancellationToken);

            var opened = WorkShift.Open(companyId, employeeId, clockIn, lastClockOut);
            if (!opened.IsSuccess)
            {
                logger.LogWarning("Clock-in rejected: provider instant {Instant:O} precedes previous clock-out {LastClockOut:O}", clockIn.UtcInstant, lastClockOut);
                return opened.Error;
            }

            db.WorkShifts.Add(opened.Value);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return opened.Value;
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueViolation(ex, WorkShiftConfiguration.OpenShiftIndexName))
        {
            // Backstop: the filtered unique index guarantees one open shift even if the lock protocol were bypassed.
            return AttendanceErrors.AlreadyClockedIn;
        }
        catch (Exception ex) when (SqlServerErrors.IsDeadlock(ex))
        {
            logger.LogWarning("Clock-in chosen as deadlock victim; not retried with the already-fetched timestamp");
            return AttendanceErrors.ConcurrentModification;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<Result<WorkShift>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, AttendanceTimestamp clockOut, CancellationToken cancellationToken)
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

            // UPDATE ... WHERE Id = @id AND RowVersion = @original: a concurrent modification cannot be overwritten.
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return shift;
        }
        catch (DbUpdateConcurrencyException)
        {
            return AttendanceErrors.ConcurrentModification;
        }
        catch (Exception ex) when (SqlServerErrors.IsDeadlock(ex))
        {
            logger.LogWarning("Clock-out chosen as deadlock victim; not retried with the already-fetched timestamp");
            return AttendanceErrors.ConcurrentModification;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Takes an update lock on the employee row for the rest of the transaction. All attendance mutations and
    /// deactivation lock this row first, so they serialize per employee in a consistent order.
    /// </summary>
    internal static Task<Employee?> LockEmployeeAsync(AttendanceDbContext db, Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        db.Employees
            .FromSql($"SELECT * FROM [Employees] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {employeeId} AND [CompanyId] = {companyId}")
            .SingleOrDefaultAsync(cancellationToken);
}
