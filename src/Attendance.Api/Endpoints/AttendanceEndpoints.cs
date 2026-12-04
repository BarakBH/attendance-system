using Attendance.Api.Errors;
using Attendance.Api.Security;
using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Attendance.Domain.Employees;

namespace Attendance.Api.Endpoints;

internal static class AttendanceEndpoints
{
    public static RouteGroupBuilder MapAttendanceEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/attendance").WithTags("Attendance");

        var me = group.MapGroup("/me").RequireAuthorization(Policies.Employee);

        me.MapGet("/current", GetCurrent)
            .WithSummary("Current attendance status of the authenticated employee.");

        me.MapPost("/clock-in", ClockIn)
            .WithSummary("Opens a shift using a fresh timestamp from the external Europe/Zurich time service. No request body; timestamps are never accepted from clients.");

        me.MapPost("/shifts/{shiftId:guid}/clock-out", ClockOut)
            .WithSummary("Closes the given open shift using a fresh external timestamp. No request body.");

        me.MapGet("/shifts", GetMyShifts)
            .WithSummary("The authenticated employee's shifts, newest first. 'from'/'to' are Europe/Zurich dates (yyyy-MM-dd) applied to the clock-in instant.");

        group.MapGet("/shifts", GetCompanyShifts)
            .RequireAuthorization(Policies.CompanyAdmin)
            .WithSummary("Company-wide shift history (administrators). Optional employeeId filter; 'from'/'to' are Europe/Zurich dates applied to the clock-in instant.");

        return api;
    }

    private static async Task<IResult> GetCurrent(ICurrentEmployeeAccessor current, IAttendanceQueries queries, CancellationToken cancellationToken)
    {
        var employee = current.Required;
        return TypedResults.Ok(await queries.GetCurrentAsync(employee.CompanyId, employee.EmployeeId, cancellationToken));
    }

    private static async Task<IResult> ClockIn(ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        var result = await attendance.ClockInAsync(current.Required, cancellationToken);
        return result.IsSuccess
            ? TypedResults.Created($"/api/attendance/me/shifts/{result.Value.Id}", result.Value)
            : result.Error.ToProblem();
    }

    private static async Task<IResult> ClockOut(Guid shiftId, ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        var result = await attendance.ClockOutAsync(current.Required, shiftId, cancellationToken);
        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    private static async Task<IResult> GetMyShifts(
        DateOnly? from, DateOnly? to, int? page, int? pageSize,
        ICurrentEmployeeAccessor current, IAttendanceQueries queries, CancellationToken cancellationToken)
    {
        var query = HistoryQuery.Create(from, to, page, pageSize);
        if (!query.IsSuccess)
        {
            return query.Error.ToProblem();
        }

        var employee = current.Required;
        return TypedResults.Ok(await queries.GetEmployeeShiftsAsync(employee.CompanyId, employee.EmployeeId, query.Value, cancellationToken));
    }

    private static async Task<IResult> GetCompanyShifts(
        Guid? employeeId, DateOnly? from, DateOnly? to, int? page, int? pageSize,
        ICurrentEmployeeAccessor current, IAttendanceQueries queries, IEmployeeDirectory directory, CancellationToken cancellationToken)
    {
        var query = HistoryQuery.Create(from, to, page, pageSize);
        if (!query.IsSuccess)
        {
            return query.Error.ToProblem();
        }

        var admin = current.Required;
        if (employeeId is { } id && !await directory.ExistsAsync(admin.CompanyId, id, cancellationToken))
        {
            // Same response whether the employee does not exist or belongs to another company.
            return EmployeeErrors.NotFound.ToProblem();
        }

        return TypedResults.Ok(await queries.GetCompanyShiftsAsync(admin.CompanyId, employeeId, query.Value, cancellationToken));
    }
}
