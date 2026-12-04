using Attendance.Application.Abstractions;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Attendance.Infrastructure.Identity;

/// <summary>
/// Creates the Identity user and the Employee in one database transaction. <see cref="UserManager{TUser}"/>
/// shares the scoped <see cref="AttendanceDbContext"/>, so its insert participates in the same transaction.
/// </summary>
internal sealed class EmployeeProvisioner(
    AttendanceDbContext db,
    UserManager<ApplicationUser> userManager,
    TimeProvider auditClock,
    ILogger<EmployeeProvisioner> logger) : IEmployeeProvisioner
{
    public async Task<Result<Guid>> CreateAsync(
        Guid companyId,
        NewEmployee employee,
        EmployeeRole role,
        Guid? createdByEmployeeId,
        CancellationToken cancellationToken)
    {
        var email = employee.Email.Trim();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var user = new ApplicationUser { UserName = email, Email = email };
            var identityResult = await userManager.CreateAsync(user, employee.InitialPassword);
            if (!identityResult.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return MapIdentityErrors(identityResult);
            }

            var entity = Employee.Create(
                companyId,
                user.Id,
                employee.FirstName,
                employee.LastName,
                role,
                auditClock.GetUtcNow().UtcDateTime,
                createdByEmployeeId);

            db.Employees.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            logger.LogInformation("Provisioned employee {EmployeeId} in company {CompanyId} with role {Role}", entity.Id, companyId, role);
            return entity.Id;
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueViolation(ex))
        {
            // Concurrent creation with the same normalized email: the unique index is the final arbiter.
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            return EmployeeErrors.EmailTaken;
        }
    }

    private static DomainError MapIdentityErrors(IdentityResult result)
    {
        if (result.Errors.Any(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return EmployeeErrors.EmailTaken;
        }

        var message = string.Join(" ", result.Errors.Select(e => e.Description));
        return new DomainError("employee.invalid_credentials_policy", message, ErrorKind.Validation);
    }
}
