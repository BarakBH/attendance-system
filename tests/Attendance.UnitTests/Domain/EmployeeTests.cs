using Attendance.Domain.Employees;
using static Attendance.UnitTests.TestTimestamps;

namespace Attendance.UnitTests.Domain;

public sealed class EmployeeTests
{
    private static Employee NewEmployee() =>
        Employee.Create(Guid.CreateVersion7(), "user-1", "Anna", "Meier", EmployeeRole.Employee, Utc(2026, 12, 1, 8, 0), null);

    [Fact]
    public void New_employee_is_active()
    {
        var employee = NewEmployee();

        Assert.True(employee.IsActive);
        Assert.Null(employee.DeactivatedAtUtc);
    }

    [Fact]
    public void Deactivate_records_audit_data()
    {
        var employee = NewEmployee();
        var adminId = Guid.CreateVersion7();

        var result = employee.Deactivate(adminId, hasOpenShift: false, Utc(2026, 12, 4, 9, 0));

        Assert.True(result.IsSuccess);
        Assert.False(employee.IsActive);
        Assert.Equal(adminId, employee.DeactivatedByEmployeeId);
        Assert.Equal(Utc(2026, 12, 4, 9, 0), employee.DeactivatedAtUtc);
    }

    [Fact]
    public void Deactivate_is_rejected_while_shift_is_open()
    {
        var employee = NewEmployee();

        var result = employee.Deactivate(Guid.CreateVersion7(), hasOpenShift: true, Utc(2026, 12, 4, 9, 0));

        Assert.Equal(EmployeeErrors.HasOpenShift, result.Error);
        Assert.True(employee.IsActive);
    }

    [Fact]
    public void Administrator_cannot_deactivate_self()
    {
        var employee = NewEmployee();

        var result = employee.Deactivate(employee.Id, hasOpenShift: false, Utc(2026, 12, 4, 9, 0));

        Assert.Equal(EmployeeErrors.CannotDeactivateSelf, result.Error);
        Assert.True(employee.IsActive);
    }

    [Fact]
    public void Deactivating_inactive_employee_is_idempotent()
    {
        var employee = NewEmployee();
        var first = Utc(2026, 12, 4, 9, 0);
        employee.Deactivate(Guid.CreateVersion7(), false, first);

        var result = employee.Deactivate(Guid.CreateVersion7(), false, Utc(2026, 12, 4, 10, 0));

        Assert.True(result.IsSuccess);
        Assert.Equal(first, employee.DeactivatedAtUtc);
    }
}
