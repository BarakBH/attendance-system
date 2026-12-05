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

/// <summary>
/// Outcome of Clock In / Clock Out. <see cref="Replayed"/> is true when the idempotency key had already committed:
/// nothing was written, and <see cref="Shift"/> is the current representation of the shift that request affected.
/// </summary>
public sealed record AttendanceMutationResult(ShiftDto Shift, bool Replayed);

/// <summary>A committed attendance request, as returned by the read-only reconciliation lookup.</summary>
public sealed record AttendanceRequestDto(AttendanceOperation Operation, ShiftDto Shift);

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

    /// <summary>Upper bound that keeps the row offset ((page - 1) * pageSize) far from integer overflow.</summary>
    public const int MaxPage = 100_000;

    /// <summary>Plausible date bounds; prevents DateTime overflow at the calendar extremes.</summary>
    public static readonly DateOnly MinDate = new(2000, 1, 1);
    public static readonly DateOnly MaxDate = new(2100, 12, 31);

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

        if (p > MaxPage)
        {
            return Invalid($"page must not exceed {MaxPage}.");
        }

        if (from is { } f0 && (f0 < MinDate || f0 > MaxDate) || to is { } t0 && (t0 < MinDate || t0 > MaxDate))
        {
            return Invalid($"Dates must be between {MinDate:yyyy-MM-dd} and {MaxDate:yyyy-MM-dd}.");
        }

        if (from is { } f && to is { } t && t < f)
        {
            return Invalid("'to' must not precede 'from'.");
        }

        return new HistoryQuery(from, to, p, size);
    }

    private static DomainError Invalid(string message) => new("request.invalid", message, ErrorKind.Validation);
}

/// <summary>
/// Validated summary range (DECISIONS D16). Both Zurich dates are required and apply to the clock-in instant, exactly
/// like the history filter. The span is limited to bound the cost of the aggregate.
/// </summary>
public sealed record SummaryQuery(DateOnly From, DateOnly To)
{
    public const int MaxDays = 366;

    public (DateTime StartUtc, DateTime EndUtcExclusive) UtcBounds() => ZurichTime.DateRangeToUtc(From, To);

    public static Result<SummaryQuery> Create(DateOnly? from, DateOnly? to)
    {
        if (from is not { } f || to is not { } t)
        {
            return Invalid("Both 'from' and 'to' are required.");
        }

        if (f < HistoryQuery.MinDate || f > HistoryQuery.MaxDate || t < HistoryQuery.MinDate || t > HistoryQuery.MaxDate)
        {
            return Invalid($"Dates must be between {HistoryQuery.MinDate:yyyy-MM-dd} and {HistoryQuery.MaxDate:yyyy-MM-dd}.");
        }

        if (t < f)
        {
            return Invalid("'to' must not precede 'from'.");
        }

        if (t.DayNumber - f.DayNumber + 1 > MaxDays)
        {
            return Invalid($"The range must not exceed {MaxDays} days.");
        }

        return new SummaryQuery(f, t);
    }

    private static DomainError Invalid(string message) => new("request.invalid", message, ErrorKind.Validation);
}

/// <summary>
/// Per-employee totals for shifts whose clock-in falls in the range. <see cref="WorkedSeconds"/> is the exact sum of
/// closed-shift durations (UTC), rounded down to whole seconds once. Open shifts are counted, never timed.
/// </summary>
public sealed record EmployeeSummaryDto(Guid EmployeeId, string EmployeeName, bool IsActive, int ClosedShifts, int OpenShifts, long WorkedSeconds);

public sealed record SummaryTotalsDto(int Employees, int ClosedShifts, int OpenShifts, long WorkedSeconds);

public sealed record AttendanceSummaryDto(DateOnly From, DateOnly To, IReadOnlyList<EmployeeSummaryDto> Employees, SummaryTotalsDto Totals);
