namespace Attendance.Domain.Common;

/// <summary>
/// Europe/Zurich time-zone rules (IANA tz database). Used only to interpret and display
/// UTC instants and to validate offsets reported by the external time provider.
/// It never reads a clock.
/// </summary>
public static class ZurichTime
{
    public const string TimeZoneId = "Europe/Zurich";

    private static readonly Lazy<TimeZoneInfo> Zone = new(() => TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId));

    /// <summary>The resolved time zone. Throws <see cref="TimeZoneNotFoundException"/> if tz data is unavailable.</summary>
    public static TimeZoneInfo Info => Zone.Value;

    /// <summary>The Zurich UTC offset that applies at the given UTC instant.</summary>
    public static TimeSpan OffsetAt(DateTime utcInstant)
    {
        EnsureUtc(utcInstant);
        return Info.GetUtcOffset(utcInstant);
    }

    /// <summary>Converts a UTC instant to Zurich local time, keeping the offset so repeated local times stay distinguishable.</summary>
    public static DateTimeOffset ToZurich(DateTime utcInstant)
    {
        EnsureUtc(utcInstant);
        return new DateTimeOffset(utcInstant).ToOffset(Info.GetUtcOffset(utcInstant));
    }

    /// <summary>
    /// UTC bounds <c>[start, endExclusive)</c> covering the Zurich calendar dates <paramref name="from"/> to <paramref name="to"/> inclusive.
    /// Zurich DST transitions happen at 02:00/03:00, so local midnight always exists and is unambiguous.
    /// </summary>
    public static (DateTime StartUtc, DateTime EndUtcExclusive) DateRangeToUtc(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            throw new ArgumentException("The end date must not precede the start date.", nameof(to));
        }

        var start = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Info);
        var end = TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Info);
        return (start, end);
    }

    internal static void EnsureUtc(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Instants must be UTC (DateTimeKind.Utc).", nameof(value));
        }
    }
}
