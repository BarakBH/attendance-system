namespace Attendance.Domain.Common;

/// <summary>Category of a business error; mapped to an HTTP status code by the API layer.</summary>
public enum ErrorKind
{
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    Unavailable,
}

/// <summary>An expected business failure with a stable machine-readable code.</summary>
public sealed record DomainError(string Code, string Message, ErrorKind Kind);
