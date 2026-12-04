using Attendance.Application.Abstractions;

namespace Attendance.Api.Security;

internal sealed class CurrentEmployeeAccessor : ICurrentEmployeeAccessor
{
    public CurrentEmployee? Current { get; private set; }

    public CurrentEmployee Required =>
        Current ?? throw new InvalidOperationException("No authenticated active employee in the current request.");

    public void Set(CurrentEmployee employee) => Current = employee;
}
