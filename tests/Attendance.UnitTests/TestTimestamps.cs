using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.UnitTests;

/// <summary>Builds deterministic provider-style timestamps for tests.</summary>
internal static class TestTimestamps
{
    public static DateTime Utc(int year, int month, int day, int hour, int minute, int second = 0) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    public static AttendanceTimestamp At(DateTime utc)
    {
        var offset = ZurichTime.OffsetAt(utc);
        var local = new DateTimeOffset(utc).ToOffset(offset);
        return new AttendanceTimestamp(utc, (int)offset.TotalSeconds, "test", local.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }
}
