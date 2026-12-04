using Attendance.Domain.Employees;

namespace Attendance.Application.Employees;

/// <summary>The authenticated employee's own profile (no credentials or security data).</summary>
public sealed record EmployeeProfile(
    Guid EmployeeId,
    Guid CompanyId,
    string CompanyName,
    string FirstName,
    string LastName,
    string Email,
    EmployeeRole Role);
