using Attendance.Domain.Attendance;
using static Attendance.UnitTests.TestTimestamps;

namespace Attendance.UnitTests.Domain;

public sealed class WorkShiftTests
{
    private static readonly Guid CompanyId = Guid.CreateVersion7();
    private static readonly Guid EmployeeId = Guid.CreateVersion7();

    [Fact]
    public void Open_records_provider_timestamp_exactly()
    {
        var clockIn = At(Utc(2026, 12, 4, 7, 30, 15));

        var shift = WorkShift.Open(CompanyId, EmployeeId, clockIn, lastClockOutUtc: null).Value;

        Assert.True(shift.IsOpen);
        Assert.Equal(clockIn.UtcInstant, shift.ClockInUtc);
        Assert.Equal(DateTimeKind.Utc, shift.ClockInUtc.Kind);
        Assert.Equal(3600, shift.ClockInUtcOffsetSeconds);
        Assert.Equal("test", shift.ClockInSource);
        Assert.Equal("Europe/Zurich", shift.TimeZoneId);
        Assert.Null(shift.Duration);
    }

    [Fact]
    public void Open_rejects_instant_before_previous_clock_out()
    {
        var result = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 12, 4, 7, 0)), lastClockOutUtc: Utc(2026, 12, 4, 8, 0));

        Assert.False(result.IsSuccess);
        Assert.Equal(AttendanceErrors.InconsistentTime, result.Error);
    }

    [Fact]
    public void Close_sets_clock_out_and_duration_from_utc()
    {
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 12, 4, 7, 0)), null).Value;

        var result = shift.Close(At(Utc(2026, 12, 4, 15, 30)));

        Assert.True(result.IsSuccess);
        Assert.False(shift.IsOpen);
        Assert.Equal(TimeSpan.FromHours(8.5), shift.Duration);
    }

    [Fact]
    public void Close_rejects_clock_out_before_clock_in()
    {
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 12, 4, 7, 0)), null).Value;

        var result = shift.Close(At(Utc(2026, 12, 4, 6, 59, 59)));

        Assert.Equal(AttendanceErrors.InconsistentTime, result.Error);
        Assert.True(shift.IsOpen);
    }

    [Fact]
    public void Close_allows_zero_length_shift()
    {
        var instant = Utc(2026, 12, 4, 7, 0);
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(instant), null).Value;

        Assert.True(shift.Close(At(instant)).IsSuccess);
        Assert.Equal(TimeSpan.Zero, shift.Duration);
    }

    [Fact]
    public void Closed_shift_cannot_be_overwritten()
    {
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 12, 4, 7, 0)), null).Value;
        var firstClockOut = At(Utc(2026, 12, 4, 15, 0));
        shift.Close(firstClockOut);

        var second = shift.Close(At(Utc(2026, 12, 4, 16, 0)));

        Assert.Equal(AttendanceErrors.ShiftAlreadyClosed, second.Error);
        Assert.Equal(firstClockOut.UtcInstant, shift.ClockOutUtc);
    }

    [Fact]
    public void Overnight_shift_is_valid()
    {
        // 22:00 Zurich (21:00 UTC) to 06:00 Zurich next day (05:00 UTC).
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 12, 4, 21, 0)), null).Value;

        Assert.True(shift.Close(At(Utc(2026, 12, 5, 5, 0))).IsSuccess);
        Assert.Equal(TimeSpan.FromHours(8), shift.Duration);
    }

    [Fact]
    public void Spring_forward_night_shift_lasts_one_hour_less_than_wall_clock_suggests()
    {
        // 2026-03-29: clocks jump 02:00 -> 03:00. 22:00 CET (21:00Z) to 06:00 CEST (04:00Z) = 7 hours.
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 3, 28, 21, 0)), null).Value;
        shift.Close(At(Utc(2026, 3, 29, 4, 0)));

        Assert.Equal(TimeSpan.FromHours(7), shift.Duration);
        Assert.Equal(3600, shift.ClockInUtcOffsetSeconds);
        Assert.Equal(7200, shift.ClockOutUtcOffsetSeconds);
    }

    [Fact]
    public void Fall_back_night_shift_lasts_one_hour_more_than_wall_clock_suggests()
    {
        // 2026-10-25: clocks fall back 03:00 -> 02:00. 22:00 CEST (20:00Z) to 06:00 CET (05:00Z) = 9 hours.
        var shift = WorkShift.Open(CompanyId, EmployeeId, At(Utc(2026, 10, 24, 20, 0)), null).Value;
        shift.Close(At(Utc(2026, 10, 25, 5, 0)));

        Assert.Equal(TimeSpan.FromHours(9), shift.Duration);
    }

    [Fact]
    public void Timestamp_rejects_non_utc_instant()
    {
        var local = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Unspecified);

        Assert.Throws<ArgumentException>(() => new AttendanceTimestamp(local, 3600, "test", "x"));
    }
}
