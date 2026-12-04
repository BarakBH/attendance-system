using Attendance.Domain.Common;
using Attendance.Domain.Employees;

namespace Attendance.Application.Employees;

public sealed record EmployeeDto(
    Guid Id,
    string FirstName,
    string LastName,
    string Email,
    EmployeeRole Role,
    bool IsActive,
    bool IsClockedIn,
    DateTime CreatedAtUtc,
    DateTime? DeactivatedAtUtc);

/// <summary>Request to create a regular employee. There is deliberately no role field (D7).</summary>
public sealed record CreateEmployeeRequest(string? FirstName, string? LastName, string? Email, string? InitialPassword);

/// <summary>Tenant-scoped employee administration.</summary>
public interface IEmployeeDirectory
{
    Task<Attendance.PagedResult<EmployeeDto>> ListAsync(Guid companyId, bool includeInactive, int page, int pageSize, CancellationToken cancellationToken);

    Task<EmployeeDto?> GetAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken);

    /// <summary>
    /// Deactivates within one transaction that locks the employee row first and checks for an open shift;
    /// afterwards revokes outstanding sessions by updating the security stamp.
    /// </summary>
    Task<Result> DeactivateAsync(Guid companyId, Guid employeeId, Guid deactivatedByEmployeeId, CancellationToken cancellationToken);
}
