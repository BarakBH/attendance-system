using Attendance.Api.Errors;
using Attendance.Api.Security;
using Attendance.Application.Abstractions;
using Attendance.Application.Employees;
using Attendance.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;

namespace Attendance.Api.Endpoints;

internal static class AuthEndpoints
{
    public const string LoginRateLimitPolicy = "login";

    public sealed record LoginRequest(string? Email, string? Password);

    public sealed record AntiforgeryTokenResponse(string RequestToken);

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/auth").WithTags("Authentication");

        group.MapGet("/antiforgery", GetAntiforgeryToken).AllowAnonymous()
            .WithSummary("Issues an antiforgery token. Call again after login and logout before the next state-changing request.");

        group.MapPost("/login", Login).AllowAnonymous().RequireRateLimiting(LoginRateLimitPolicy)
            .WithSummary("Signs in with email and password and issues the authentication cookie.");

        group.MapPost("/logout", Logout).RequireAuthorization(Policies.Employee)
            .WithSummary("Signs out and clears the authentication cookie.");

        group.MapGet("/me", Me).RequireAuthorization(Policies.Employee)
            .WithSummary("Returns the authenticated employee's profile.");

        return api;
    }

    private static Ok<AntiforgeryTokenResponse> GetAntiforgeryToken(HttpContext context, IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new AntiforgeryTokenResponse(tokens.RequestToken!));
    }

    private static async Task<IResult> Login(
        LoginRequest request,
        AccountService accounts,
        SignInManager<ApplicationUser> signInManager,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password)
            || request.Email.Length > 256 || request.Password.Length > 256)
        {
            return ApiProblems.Validation("Email and password are required.");
        }

        var verification = await accounts.VerifyCredentialsAsync(request.Email, request.Password, cancellationToken);
        if (!verification.IsSuccess)
        {
            return verification.Error.ToProblem();
        }

        // Session cookie with an 8-hour, non-sliding ticket (configured in Program).
        await signInManager.SignInAsync(verification.Value, isPersistent: false);

        var membership = await accounts.FindActiveEmployeeAsync(verification.Value.Id, cancellationToken);
        var profile = membership is null ? null : await accounts.GetProfileAsync(membership.EmployeeId, membership.CompanyId, cancellationToken);
        if (profile is null)
        {
            // Deactivated between verification and sign-in: do not leave an authentication cookie behind.
            await signInManager.SignOutAsync();
            return AccountService.InvalidCredentials.ToProblem();
        }

        return TypedResults.Ok(profile);
    }

    private static async Task<NoContent> Logout(SignInManager<ApplicationUser> signInManager)
    {
        await signInManager.SignOutAsync();
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<EmployeeProfile>, NotFound>> Me(
        ICurrentEmployeeAccessor current,
        AccountService accounts,
        CancellationToken cancellationToken)
    {
        var employee = current.Required;
        var profile = await accounts.GetProfileAsync(employee.EmployeeId, employee.CompanyId, cancellationToken);
        return profile is null ? TypedResults.NotFound() : TypedResults.Ok(profile);
    }
}
