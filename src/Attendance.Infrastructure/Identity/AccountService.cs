using Attendance.Application.Abstractions;
using Attendance.Application.Employees;
using Attendance.Domain.Common;
using Attendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Infrastructure.Identity;

/// <summary>Credential verification and membership lookups used by the authentication endpoints.</summary>
public sealed class AccountService(
    AttendanceDbContext db,
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager)
{
    /// <summary>Single generic failure: never reveals whether the account exists, is locked or is inactive.</summary>
    public static readonly DomainError InvalidCredentials =
        new("auth.invalid_credentials", "The email address or password is incorrect.", ErrorKind.Unauthorized);

    /// <summary>
    /// Verifies the password (counting failures towards lockout) and requires an active employee membership.
    /// Does not issue a cookie.
    /// </summary>
    public async Task<Result<ApplicationUser>> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(email.Trim());
        if (user is null)
        {
            return InvalidCredentials;
        }

        var check = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (!check.Succeeded)
        {
            return InvalidCredentials;
        }

        var isActive = await db.Employees.AsNoTracking()
            .Where(e => e.UserId == user.Id)
            .Select(e => (bool?)e.IsActive)
            .SingleOrDefaultAsync(cancellationToken);

        return isActive == true ? user : InvalidCredentials;
    }

    /// <summary>Resolves the active membership for an authenticated user id, or <c>null</c> if missing or inactive.</summary>
    public Task<CurrentEmployee?> FindActiveEmployeeAsync(string userId, CancellationToken cancellationToken) =>
        db.Employees.AsNoTracking()
            .Where(e => e.UserId == userId && e.IsActive)
            .Select(e => new CurrentEmployee(e.Id, e.CompanyId, e.UserId, e.Role))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<EmployeeProfile?> GetProfileAsync(Guid employeeId, Guid companyId, CancellationToken cancellationToken) =>
        (from e in db.Employees.AsNoTracking()
         join c in db.Companies on e.CompanyId equals c.Id
         join u in db.Users on e.UserId equals u.Id
         where e.Id == employeeId && e.CompanyId == companyId
         select new EmployeeProfile(e.Id, c.Id, c.Name, e.FirstName, e.LastName, u.Email!, e.Role))
        .SingleOrDefaultAsync(cancellationToken);

    /// <summary>Invalidates outstanding cookies for the user at the next security-stamp validation.</summary>
    public async Task RevokeSessionsAsync(string userId)
    {
        var user = await userManager.FindByIdAsync(userId);
        if (user is not null)
        {
            await userManager.UpdateSecurityStampAsync(user);
        }
    }
}
