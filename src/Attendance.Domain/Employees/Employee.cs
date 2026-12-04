using Attendance.Domain.Common;

namespace Attendance.Domain.Employees;

/// <summary>
/// Company membership of an authenticated identity. Employees are soft-deactivated only,
/// so their attendance history is preserved.
/// </summary>
public sealed class Employee
{
    public const int MaxNameLength = 100;

    private Employee() { }

    public Guid Id { get; private set; }

    public Guid CompanyId { get; private set; }

    /// <summary>The ASP.NET Core Identity user id (one identity ↔ one employee).</summary>
    public string UserId { get; private set; } = string.Empty;

    public string FirstName { get; private set; } = string.Empty;

    public string LastName { get; private set; } = string.Empty;

    public EmployeeRole Role { get; private set; }

    public bool IsActive { get; private set; }

    /// <summary>Audit metadata (server clock); not an attendance timestamp.</summary>
    public DateTime CreatedAtUtc { get; private set; }

    public Guid? CreatedByEmployeeId { get; private set; }

    /// <summary>Audit metadata (server clock); not an attendance timestamp.</summary>
    public DateTime? DeactivatedAtUtc { get; private set; }

    public Guid? DeactivatedByEmployeeId { get; private set; }

    public byte[] RowVersion { get; private set; } = [];

    public static Employee Create(
        Guid companyId,
        string userId,
        string firstName,
        string lastName,
        EmployeeRole role,
        DateTime createdAtUtc,
        Guid? createdByEmployeeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(firstName);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastName);
        if (companyId == Guid.Empty)
        {
            throw new ArgumentException("Company id is required.", nameof(companyId));
        }

        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }

        ZurichTime.EnsureUtc(createdAtUtc);

        return new Employee
        {
            Id = Guid.CreateVersion7(),
            CompanyId = companyId,
            UserId = userId,
            FirstName = firstName.Trim(),
            LastName = lastName.Trim(),
            Role = role,
            IsActive = true,
            CreatedAtUtc = createdAtUtc,
            CreatedByEmployeeId = createdByEmployeeId,
        };
    }

    /// <summary>
    /// Deactivates the employee. The caller must verify — inside the same transaction that holds the
    /// employee row lock — that no open shift exists (<paramref name="hasOpenShift"/>).
    /// </summary>
    public Result Deactivate(Guid deactivatedByEmployeeId, bool hasOpenShift, DateTime deactivatedAtUtc)
    {
        ZurichTime.EnsureUtc(deactivatedAtUtc);

        if (deactivatedByEmployeeId == Id)
        {
            return EmployeeErrors.CannotDeactivateSelf;
        }

        if (!IsActive)
        {
            // Idempotent: deactivating an inactive employee is a no-op.
            return Result.Success();
        }

        if (hasOpenShift)
        {
            return EmployeeErrors.HasOpenShift;
        }

        IsActive = false;
        DeactivatedAtUtc = deactivatedAtUtc;
        DeactivatedByEmployeeId = deactivatedByEmployeeId;
        return Result.Success();
    }
}
