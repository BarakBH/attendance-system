using Attendance.Domain.Employees;

namespace Attendance.Application.Abstractions;

/// <summary>
/// The authenticated employee, resolved from the database on every request (never from client input
/// or cached claims). The tenant boundary is <see cref="CompanyId"/>.
/// </summary>
public sealed record CurrentEmployee(Guid EmployeeId, Guid CompanyId, string UserId, EmployeeRole Role);

public interface ICurrentEmployeeAccessor
{
    /// <summary>The current employee, or <c>null</c> for anonymous requests.</summary>
    CurrentEmployee? Current { get; }

    /// <summary>The current employee; throws if the request is not authenticated as an active employee.</summary>
    CurrentEmployee Required { get; }
}
