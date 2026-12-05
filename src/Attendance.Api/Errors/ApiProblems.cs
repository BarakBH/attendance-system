using System.Globalization;
using Attendance.Domain.Common;

namespace Attendance.Api.Errors;

/// <summary>Maps expected business errors to RFC 9457 ProblemDetails responses with a stable <c>code</c> extension.</summary>
internal static class ApiProblems
{
    /// <summary>Suggested client back-off for time-provider failures (503).</summary>
    private const int RetryAfterSeconds = 5;

    public static IResult ToProblem(this DomainError error)
    {
        var status = error.Kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.Unprocessable => StatusCodes.Status422UnprocessableEntity,
            ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };

        var problem = Problem(status, error.Code, error.Message);
        return status == StatusCodes.Status503ServiceUnavailable ? new RetryAfterResult(problem, RetryAfterSeconds) : problem;
    }

    public static IResult Problem(int status, string code, string detail) =>
        TypedResults.Problem(
            statusCode: status,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });

    public static IResult Validation(string detail) =>
        Problem(StatusCodes.Status400BadRequest, "request.invalid", detail);

    public static IResult IdempotencyKeyInvalid() =>
        Problem(StatusCodes.Status400BadRequest, "request.idempotency_key_invalid", "Exactly one Idempotency-Key header containing a non-empty UUID is required.");

    public static IResult AntiforgeryInvalid() =>
        Problem(StatusCodes.Status400BadRequest, "security.antiforgery_invalid", "The antiforgery token is missing or invalid. Refresh the token and retry.");

    private sealed class RetryAfterResult(IResult inner, int seconds) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return inner.ExecuteAsync(httpContext);
        }
    }
}
