namespace Attendance.Domain.Common;

/// <summary>Category of a business error; mapped to an HTTP status code by the API layer.</summary>
public enum ErrorKind
{
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,

    /// <summary>A well-formed request that cannot be processed as sent (e.g. an idempotency key reused for a different request).</summary>
    Unprocessable,
    Unavailable,
}

/// <summary>An expected business failure with a stable machine-readable code.</summary>
public sealed record DomainError(string Code, string Message, ErrorKind Kind);
