using System.Security.Claims;
using Attendance.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Attendance.Api.Security;

/// <summary>
/// Resolves the authenticated user's company membership from the database on every request.
/// Cookie claims are never trusted for tenant, role or active state. If the membership is missing or
/// inactive, the cookie is cleared and the request continues as anonymous, so protected endpoints
/// return 401 even for cookies issued before deactivation.
/// </summary>
internal sealed class CurrentEmployeeMiddleware(RequestDelegate next, ILogger<CurrentEmployeeMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, AccountService accounts, CurrentEmployeeAccessor accessor)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var employee = userId is null ? null : await accounts.FindActiveEmployeeAsync(userId, context.RequestAborted);

            if (employee is null)
            {
                logger.LogWarning("Rejected authenticated session without an active employee membership");
                await context.SignOutAsync(IdentityConstants.ApplicationScheme);
                context.User = new ClaimsPrincipal(new ClaimsIdentity());
            }
            else
            {
                accessor.Set(employee);
            }
        }

        await next(context);
    }
}
