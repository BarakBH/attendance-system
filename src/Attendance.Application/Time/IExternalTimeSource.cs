using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Application.Time;

/// <summary>
/// The exclusive source of attendance timestamps: an external Europe/Zurich time service.
/// Implementations must never fall back to a local clock. Each call must obtain a fresh value.
/// </summary>
public interface IExternalTimeSource
{
    /// <summary>
    /// Returns a validated timestamp, or <see cref="TimeErrors.ProviderUnavailable"/> /
    /// <see cref="TimeErrors.InvalidProviderResponse"/>. Throws <see cref="OperationCanceledException"/>
    /// only when <paramref name="cancellationToken"/> is cancelled by the caller.
    /// </summary>
    Task<Result<AttendanceTimestamp>> GetCurrentTimeAsync(CancellationToken cancellationToken);
}

public static class TimeErrors
{
    public static readonly DomainError ProviderUnavailable =
        new("time.provider_unavailable", "The external time service is unavailable. Nothing was recorded; please try again.", ErrorKind.Unavailable);

    public static readonly DomainError InvalidProviderResponse =
        new("time.provider_invalid_response", "The external time service returned an invalid response. Nothing was recorded; please try again.", ErrorKind.Unavailable);
}
