using System.Data;
using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Attendance.Infrastructure.Persistence;

/// <summary>Tenant-scoped employee administration. Every operation is filtered by the administrator's company id.</summary>
internal sealed class EmployeeDirectory(
    AttendanceDbContext db,
    AccountService accounts,
    TimeProvider auditClock,
    ILogger<EmployeeDirectory> logger) : IEmployeeDirectory
{
    public async Task<PagedResult<EmployeeDto>> ListAsync(Guid companyId, bool includeInactive, int page, int pageSize, CancellationToken cancellationToken)
    {
        // Filter and order on the entity, then project: EF cannot translate predicates on constructor-built DTOs.
        var employees = db.Employees.AsNoTracking().Where(e => e.CompanyId == companyId);
        if (!includeInactive)
        {
            employees = employees.Where(e => e.IsActive);
        }

        var total = await employees.CountAsync(cancellationToken);
        var items = await Project(employees
                .OrderBy(e => e.LastName).ThenBy(e => e.FirstName).ThenBy(e => e.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize))
            .ToListAsync(cancellationToken);

        return new PagedResult<EmployeeDto>(items, page, pageSize, total);
    }

    public Task<EmployeeDto?> GetAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        Project(db.Employees.AsNoTracking().Where(e => e.CompanyId == companyId && e.Id == employeeId)).SingleOrDefaultAsync(cancellationToken);

    public Task<bool> ExistsAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) =>
        db.Employees.AnyAsync(e => e.Id == employeeId && e.CompanyId == companyId, cancellationToken);

    public async Task<Result> DeactivateAsync(Guid companyId, Guid employeeId, Guid deactivatedByEmployeeId, CancellationToken cancellationToken)
    {
        string userId;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            // Same lock order as Clock In / Clock Out: employee row first.
            var employee = await AttendanceStore.LockEmployeeAsync(db, companyId, employeeId, cancellationToken);
            if (employee is null)
            {
                return EmployeeErrors.NotFound;
            }

            var hasOpenShift = await db.WorkShifts.AnyAsync(s => s.CompanyId == companyId && s.EmployeeId == employeeId && s.ClockOutUtc == null, cancellationToken);
            var wasActive = employee.IsActive;
            var result = employee.Deactivate(deactivatedByEmployeeId, hasOpenShift, auditClock.GetUtcNow().UtcDateTime);
            if (!result.IsSuccess || !wasActive)
            {
                return result;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            userId = employee.UserId;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Domain.Attendance.AttendanceErrors.ConcurrentModification;
        }
        catch (Exception ex) when (SqlServerErrors.IsDeadlock(ex))
        {
            return Domain.Attendance.AttendanceErrors.ConcurrentModification;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        // Second, independent revocation path (the per-request membership check already rejects the employee).
        await accounts.RevokeSessionsAsync(userId);
        logger.LogInformation("Employee {EmployeeId} deactivated by {AdminId}", employeeId, deactivatedByEmployeeId);
        return Result.Success();
    }

    /// <summary>Projects already tenant-filtered employees. Callers must apply the company filter.</summary>
    private IQueryable<EmployeeDto> Project(IQueryable<Employee> employees) =>
        from e in employees
        join u in db.Users on e.UserId equals u.Id
        select new EmployeeDto(
            e.Id,
            e.FirstName,
            e.LastName,
            u.Email!,
            e.Role,
            e.IsActive,
            db.WorkShifts.Any(s => s.CompanyId == e.CompanyId && s.EmployeeId == e.Id && s.ClockOutUtc == null),
            e.CreatedAtUtc,
            e.DeactivatedAtUtc);
}
