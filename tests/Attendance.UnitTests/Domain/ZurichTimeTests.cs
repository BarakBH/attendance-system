using Attendance.Domain.Common;
using static Attendance.UnitTests.TestTimestamps;

namespace Attendance.UnitTests.Domain;

public sealed class ZurichTimeTests
{
    [Theory]
    [InlineData(2026, 1, 15, 3600)]   // winter: CET, UTC+1
    [InlineData(2026, 7, 15, 7200)]   // summer: CEST, UTC+2
    public void Offset_follows_tz_rules_without_hardcoding(int year, int month, int day, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ZurichTime.OffsetAt(Utc(year, month, day, 12, 0)));
    }

    [Fact]
    public void Spring_forward_transition_switches_offset_at_0100_utc()
    {
        Assert.Equal(TimeSpan.FromHours(1), ZurichTime.OffsetAt(Utc(2026, 3, 29, 0, 59, 59)));
        Assert.Equal(TimeSpan.FromHours(2), ZurichTime.OffsetAt(Utc(2026, 3, 29, 1, 0)));
    }

    [Fact]
    public void Repeated_fall_back_local_time_is_distinguished_by_offset()
    {
        // 02:30 local occurs twice on 2026-10-25: first at 00:30Z (CEST), then at 01:30Z (CET).
        var first = ZurichTime.ToZurich(Utc(2026, 10, 25, 0, 30));
        var second = ZurichTime.ToZurich(Utc(2026, 10, 25, 1, 30));

        Assert.Equal(first.DateTime, second.DateTime);
        Assert.Equal(TimeSpan.FromHours(2), first.Offset);
        Assert.Equal(TimeSpan.FromHours(1), second.Offset);
        Assert.True(ZurichTime.Info.IsAmbiguousTime(first.DateTime));
    }

    [Fact]
    public void Date_range_covers_zurich_calendar_days_in_utc()
    {
        var (start, end) = ZurichTime.DateRangeToUtc(new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 4));

        Assert.Equal(Utc(2026, 12, 3, 23, 0), start);
        Assert.Equal(Utc(2026, 12, 4, 23, 0), end);
        Assert.Equal(DateTimeKind.Utc, start.Kind);
    }

    [Fact]
    public void Date_range_over_spring_forward_day_is_23_hours()
    {
        var (start, end) = ZurichTime.DateRangeToUtc(new DateOnly(2026, 3, 29), new DateOnly(2026, 3, 29));

        Assert.Equal(TimeSpan.FromHours(23), end - start);
    }

    [Fact]
    public void Date_range_over_fall_back_day_is_25_hours()
    {
        var (start, end) = ZurichTime.DateRangeToUtc(new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 25));

        Assert.Equal(TimeSpan.FromHours(25), end - start);
    }

    [Fact]
    public void Date_range_rejects_inverted_bounds()
    {
        Assert.Throws<ArgumentException>(() => ZurichTime.DateRangeToUtc(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 4)));
    }
}
