using Attendance.Api.Errors;
using Microsoft.AspNetCore.Antiforgery;

namespace Attendance.Api.Security;

/// <summary>
/// Validates the antiforgery token (cookie + <c>X-XSRF-TOKEN</c> header) on every state-changing request,
/// including login and logout. Minimal APIs only validate form-bound endpoints automatically.
/// </summary>
internal sealed class AntiforgeryValidationFilter(IAntiforgery antiforgery, ILogger<AntiforgeryValidationFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)))
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException ex)
            {
                logger.LogWarning("Antiforgery validation failed: {Reason}", ex.Message);
                return ApiProblems.AntiforgeryInvalid();
            }
        }

        return await next(context);
    }
}
