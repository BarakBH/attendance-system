using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Attendance;

/// <summary>
/// A shift as exposed by the API. UTC instants are authoritative; the Zurich values carry their offset so
/// repeated local times during the DST fall-back hour remain unambiguous. Duration is computed from UTC.
/// </summary>
public sealed record ShiftDto(
    Guid Id,
    Guid EmployeeId,
    string? EmployeeName,
    DateTime ClockInUtc,
    DateTimeOffset ClockInZurich,
    DateTime? ClockOutUtc,
    DateTimeOffset? ClockOutZurich,
    long? DurationSeconds,
    string TimeSource)
{
    public static ShiftDto From(WorkShift shift, string? employeeName = null) =>
        Create(shift.Id, shift.EmployeeId, employeeName, shift.ClockInUtc, shift.ClockOutUtc, shift.ClockInSource);

    public static ShiftDto Create(Guid id, Guid employeeId, string? employeeName, DateTime clockInUtc, DateTime? clockOutUtc, string source) =>
        new(
            id,
            employeeId,
            employeeName,
            clockInUtc,
            ZurichTime.ToZurich(clockInUtc),
            clockOutUtc,
            clockOutUtc is { } outUtc ? ZurichTime.ToZurich(outUtc) : null,
            clockOutUtc is { } end ? (long)(end - clockInUtc).TotalSeconds : null,
            source);
}

public enum AttendanceStatus
{
    ClockedOut,
    ClockedIn,
}

public sealed record CurrentAttendanceDto(AttendanceStatus Status, ShiftDto? OpenShift);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>Validated history query. <c>From</c>/<c>To</c> are Zurich calendar dates applied to the clock-in instant.</summary>
public sealed record HistoryQuery(DateOnly? From, DateOnly? To, int Page, int PageSize)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public (DateTime? StartUtc, DateTime? EndUtcExclusive) UtcBounds()
    {
        DateTime? start = From is { } f ? ZurichTime.DateRangeToUtc(f, f).StartUtc : null;
        DateTime? end = To is { } t ? ZurichTime.DateRangeToUtc(t, t).EndUtcExclusive : null;
        return (start, end);
    }

    public static Result<HistoryQuery> Create(DateOnly? from, DateOnly? to, int? page, int? pageSize)
    {
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        if (p < 1)
        {
            return Invalid("page must be 1 or greater.");
        }

        if (size is < 1 or > MaxPageSize)
        {
            return Invalid($"pageSize must be between 1 and {MaxPageSize}.");
        }

        if (from is { } f && to is { } t && t < f)
        {
            return Invalid("'to' must not precede 'from'.");
        }

        return new HistoryQuery(from, to, p, size);
    }

    private static DomainError Invalid(string message) => new("request.invalid", message, ErrorKind.Validation);
}
