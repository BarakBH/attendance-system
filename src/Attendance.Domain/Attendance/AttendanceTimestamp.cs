using Attendance.Domain.Common;

namespace Attendance.Domain.Attendance;

/// <summary>
/// An attendance instant obtained from the external time provider.
/// <see cref="UtcInstant"/> is the normalized UTC instant; <see cref="UtcOffsetSeconds"/>, <see cref="Source"/>
/// and <see cref="ProviderValue"/> preserve how the provider reported it, for traceability.
/// </summary>
public sealed record AttendanceTimestamp
{
    public const int MaxSourceLength = 64;
    public const int MaxProviderValueLength = 64;
    public const int MaxAbsoluteOffsetSeconds = 18 * 3600;

    public AttendanceTimestamp(DateTime utcInstant, int utcOffsetSeconds, string source, string providerValue)
    {
        ZurichTime.EnsureUtc(utcInstant);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerValue);
        if (Math.Abs(utcOffsetSeconds) > MaxAbsoluteOffsetSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(utcOffsetSeconds));
        }

        if (source.Length > MaxSourceLength || providerValue.Length > MaxProviderValueLength)
        {
            throw new ArgumentException("Source or provider value exceeds the maximum length.");
        }

        UtcInstant = utcInstant;
        UtcOffsetSeconds = utcOffsetSeconds;
        Source = source;
        ProviderValue = providerValue;
    }

    public DateTime UtcInstant { get; }

    public int UtcOffsetSeconds { get; }

    public string Source { get; }

    public string ProviderValue { get; }
}
