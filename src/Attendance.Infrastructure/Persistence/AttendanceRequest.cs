using Attendance.Application.Attendance;

namespace Attendance.Infrastructure.Persistence;

/// <summary>
/// Idempotency ledger entry (DECISIONS D1): the attendance event that an employee's request key committed.
/// Inserted only in the same transaction as that event, under the employee row lock, and never updated or deleted.
/// </summary>
internal sealed class AttendanceRequest
{
    private AttendanceRequest() { }

    public AttendanceRequest(Guid companyId, Guid employeeId, Guid requestKey, AttendanceOperation operation, Guid shiftId)
    {
        CompanyId = companyId;
        EmployeeId = employeeId;
        RequestKey = requestKey;
        Operation = operation;
        ShiftId = shiftId;
    }

    public Guid CompanyId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public Guid RequestKey { get; private set; }

    public AttendanceOperation Operation { get; private set; }

    public Guid ShiftId { get; private set; }
}
