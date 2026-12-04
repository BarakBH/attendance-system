using Attendance.Domain.Common;

namespace Attendance.Api.Errors;

/// <summary>Maps expected business errors to RFC 9457 ProblemDetails responses with a stable <c>code</c> extension.</summary>
internal static class ApiProblems
{
    public static IResult ToProblem(this DomainError error)
    {
        var status = error.Kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };

        return Problem(status, error.Code, error.Message);
    }

    public static IResult Problem(int status, string code, string detail) =>
        TypedResults.Problem(
            statusCode: status,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });

    public static IResult Validation(string detail) =>
        Problem(StatusCodes.Status400BadRequest, "request.invalid", detail);

    public static IResult AntiforgeryInvalid() =>
        Problem(StatusCodes.Status400BadRequest, "security.antiforgery_invalid", "The antiforgery token is missing or invalid. Refresh the token and retry.");
}
