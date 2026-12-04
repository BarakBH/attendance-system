using Attendance.Domain.Common;
using Attendance.Domain.Employees;

namespace Attendance.Application.Abstractions;

public sealed record NewEmployee(string Email, string FirstName, string LastName, string InitialPassword);

/// <summary>
/// Creates an identity (credentials) and its company membership atomically:
/// both are committed in one database transaction or neither is.
/// </summary>
public interface IEmployeeProvisioner
{
    Task<Result<Guid>> CreateAsync(
        Guid companyId,
        NewEmployee employee,
        EmployeeRole role,
        Guid? createdByEmployeeId,
        CancellationToken cancellationToken);
}
