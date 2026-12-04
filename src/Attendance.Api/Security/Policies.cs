using Attendance.Application.Abstractions;
using Attendance.Domain.Employees;
using Microsoft.AspNetCore.Authorization;

namespace Attendance.Api.Security;

internal static class Policies
{
    /// <summary>Any authenticated, active employee (including administrators).</summary>
    public const string Employee = "ActiveEmployee";

    /// <summary>Active employee with the CompanyAdmin role, as stored in the database.</summary>
    public const string CompanyAdmin = "CompanyAdmin";

    public static void AddAttendancePolicies(this AuthorizationBuilder builder) =>
        builder
            .AddPolicy(Employee, p => p.RequireAuthenticatedUser().AddRequirements(new ActiveEmployeeRequirement(null)))
            .AddPolicy(CompanyAdmin, p => p.RequireAuthenticatedUser().AddRequirements(new ActiveEmployeeRequirement(EmployeeRole.CompanyAdmin)));
}

internal sealed record ActiveEmployeeRequirement(EmployeeRole? RequiredRole) : IAuthorizationRequirement;

/// <summary>Authorizes against the membership resolved from the database, not against cookie claims.</summary>
internal sealed class ActiveEmployeeHandler(ICurrentEmployeeAccessor accessor) : AuthorizationHandler<ActiveEmployeeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveEmployeeRequirement requirement)
    {
        var current = accessor.Current;
        if (current is not null && (requirement.RequiredRole is null || current.Role == requirement.RequiredRole))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
