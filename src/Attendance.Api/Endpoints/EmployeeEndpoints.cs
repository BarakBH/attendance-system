using Attendance.Api.Errors;
using Attendance.Api.Security;
using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Attendance.Domain.Employees;

namespace Attendance.Api.Endpoints;

internal static class EmployeeEndpoints
{
    public static RouteGroupBuilder MapEmployeeEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/employees").WithTags("Employees").RequireAuthorization(Policies.CompanyAdmin);

        group.MapGet("/", List).WithSummary("Employees of the administrator's company.");
        group.MapPost("/", Create).WithSummary("Creates a regular employee in the administrator's company. There is no role field.");
        group.MapGet("/{employeeId:guid}", Get).WithSummary("An employee of the administrator's company.");
        group.MapPost("/{employeeId:guid}/deactivate", Deactivate)
            .WithSummary("Soft-deactivates an employee. Rejected with 409 while the employee has an open shift or when targeting oneself.");

        return api;
    }

    private static async Task<IResult> List(
        bool? includeInactive, int? page, int? pageSize,
        ICurrentEmployeeAccessor current, IEmployeeDirectory directory, CancellationToken cancellationToken)
    {
        var p = page ?? 1;
        var size = pageSize ?? HistoryQuery.DefaultPageSize;
        if (p is < 1 or > HistoryQuery.MaxPage || size is < 1 or > HistoryQuery.MaxPageSize)
        {
            return ApiProblems.Validation($"page must be between 1 and {HistoryQuery.MaxPage} and pageSize between 1 and {HistoryQuery.MaxPageSize}.");
        }

        return TypedResults.Ok(await directory.ListAsync(current.Required.CompanyId, includeInactive ?? true, p, size, cancellationToken));
    }

    private static async Task<IResult> Create(
        CreateEmployeeRequest request, ICurrentEmployeeAccessor current, EmployeeAdminService admin, CancellationToken cancellationToken)
    {
        var result = await admin.CreateAsync(current.Required, request, cancellationToken);
        return result.IsSuccess
            ? TypedResults.Created($"/api/employees/{result.Value.Id}", result.Value)
            : result.Error.ToProblem();
    }

    private static async Task<IResult> Get(Guid employeeId, ICurrentEmployeeAccessor current, IEmployeeDirectory directory, CancellationToken cancellationToken)
    {
        var employee = await directory.GetAsync(current.Required.CompanyId, employeeId, cancellationToken);
        return employee is null ? EmployeeErrors.NotFound.ToProblem() : TypedResults.Ok(employee);
    }

    private static async Task<IResult> Deactivate(
        Guid employeeId, ICurrentEmployeeAccessor current, EmployeeAdminService admin, IEmployeeDirectory directory, CancellationToken cancellationToken)
    {
        var result = await admin.DeactivateAsync(current.Required, employeeId, cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Error.ToProblem();
        }

        var employee = await directory.GetAsync(current.Required.CompanyId, employeeId, cancellationToken);
        return employee is null ? EmployeeErrors.NotFound.ToProblem() : TypedResults.Ok(employee);
    }
}
