using Attendance.Domain.Common;

namespace Attendance.Domain.Employees;

public static class EmployeeErrors
{
    public static readonly DomainError NotFound =
        new("employee.not_found", "The employee was not found.", ErrorKind.NotFound);

    public static readonly DomainError Inactive =
        new("employee.inactive", "The employee is inactive and cannot record attendance.", ErrorKind.Forbidden);

    public static readonly DomainError HasOpenShift =
        new("employee.has_open_shift", "The employee has an open shift. The shift must be closed before the employee can be deactivated.", ErrorKind.Conflict);

    public static readonly DomainError CannotDeactivateSelf =
        new("employee.cannot_deactivate_self", "Administrators cannot deactivate their own account.", ErrorKind.Conflict);

    public static readonly DomainError EmailTaken =
        new("employee.email_taken", "An account with this email address already exists.", ErrorKind.Conflict);
}
