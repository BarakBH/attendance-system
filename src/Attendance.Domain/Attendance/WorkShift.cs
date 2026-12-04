using Attendance.Domain.Common;

namespace Attendance.Domain.Attendance;

/// <summary>
/// A work shift: opened by Clock In, closed exactly once by Clock Out. A closed shift is immutable.
/// All instants come from the external time provider.
/// </summary>
public sealed class WorkShift
{
    private WorkShift() { }

    public Guid Id { get; private set; }

    public Guid CompanyId { get; private set; }

    public Guid EmployeeId { get; private set; }

    /// <summary>Time zone in which the shift is interpreted for display and reporting.</summary>
    public string TimeZoneId { get; private set; } = ZurichTime.TimeZoneId;

    public DateTime ClockInUtc { get; private set; }

    public int ClockInUtcOffsetSeconds { get; private set; }

    public string ClockInSource { get; private set; } = string.Empty;

    public string ClockInProviderValue { get; private set; } = string.Empty;

    public DateTime? ClockOutUtc { get; private set; }

    public int? ClockOutUtcOffsetSeconds { get; private set; }

    public string? ClockOutSource { get; private set; }

    public string? ClockOutProviderValue { get; private set; }

    public byte[] RowVersion { get; private set; } = [];

    public bool IsOpen => ClockOutUtc is null;

    /// <summary>Elapsed time computed from UTC instants (never from local wall-clock values).</summary>
    public TimeSpan? Duration => ClockOutUtc - ClockInUtc;

    /// <summary>
    /// Opens a shift. <paramref name="lastClockOutUtc"/> is the employee's most recent clock-out, read
    /// inside the transaction holding the employee lock; a provider instant earlier than it is rejected.
    /// </summary>
    public static Result<WorkShift> Open(Guid companyId, Guid employeeId, AttendanceTimestamp clockIn, DateTime? lastClockOutUtc)
    {
        ArgumentNullException.ThrowIfNull(clockIn);
        if (lastClockOutUtc is { } last && clockIn.UtcInstant < last)
        {
            return AttendanceErrors.InconsistentTime;
        }

        return new WorkShift
        {
            Id = Guid.CreateVersion7(),
            CompanyId = companyId,
            EmployeeId = employeeId,
            TimeZoneId = ZurichTime.TimeZoneId,
            ClockInUtc = clockIn.UtcInstant,
            ClockInUtcOffsetSeconds = clockIn.UtcOffsetSeconds,
            ClockInSource = clockIn.Source,
            ClockInProviderValue = clockIn.ProviderValue,
        };
    }

    /// <summary>Closes the shift. Fails if it is already closed or if the instant precedes clock-in.</summary>
    public Result Close(AttendanceTimestamp clockOut)
    {
        ArgumentNullException.ThrowIfNull(clockOut);
        if (!IsOpen)
        {
            return AttendanceErrors.ShiftAlreadyClosed;
        }

        if (clockOut.UtcInstant < ClockInUtc)
        {
            return AttendanceErrors.InconsistentTime;
        }

        ClockOutUtc = clockOut.UtcInstant;
        ClockOutUtcOffsetSeconds = clockOut.UtcOffsetSeconds;
        ClockOutSource = clockOut.Source;
        ClockOutProviderValue = clockOut.ProviderValue;
        return Result.Success();
    }
}
