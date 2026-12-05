using Attendance.Domain.Common;

namespace Attendance.Domain.Attendance;

public static class AttendanceErrors
{
    public static readonly DomainError AlreadyClockedIn =
        new("attendance.already_clocked_in", "The employee already has an open shift.", ErrorKind.Conflict);

    public static readonly DomainError ShiftNotFound =
        new("attendance.shift_not_found", "The shift was not found.", ErrorKind.NotFound);

    public static readonly DomainError ShiftAlreadyClosed =
        new("attendance.shift_already_closed", "The shift has already been closed.", ErrorKind.Conflict);

    public static readonly DomainError ConcurrentModification =
        new("attendance.concurrent_modification", "The attendance record was modified concurrently. Refresh the current status and try again.", ErrorKind.Conflict);

    /// <summary>The idempotency key was already used by this employee for a different operation or a different shift.</summary>
    public static readonly DomainError IdempotencyKeyReused =
        new("attendance.idempotency_key_reused", "This Idempotency-Key was already used for a different attendance request. Use a new key for a new action.", ErrorKind.Unprocessable);

    public static readonly DomainError RequestNotFound =
        new("attendance.request_not_found", "No committed attendance request with this key is visible.", ErrorKind.NotFound);

    /// <summary>
    /// The provider returned an instant that contradicts already recorded attendance
    /// (e.g. clock-out before clock-in). Treated as an unreliable time source; nothing is persisted.
    /// </summary>
    public static readonly DomainError InconsistentTime =
        new("time.inconsistent", "The external time service returned a time that is inconsistent with recorded attendance. Nothing was recorded.", ErrorKind.Unavailable);
}
