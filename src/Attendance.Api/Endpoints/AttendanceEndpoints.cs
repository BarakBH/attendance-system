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
            .WithSummary("Opens a shift using a fresh timestamp from the external Europe/Zurich time service. No request body; timestamps are never accepted from clients. Requires an Idempotency-Key (UUID): resending the same key replays the committed result (Idempotent-Replayed: true) without recording another event.");

        me.MapPost("/shifts/{shiftId:guid}/clock-out", ClockOut)
            .WithSummary("Closes the given open shift using a fresh external timestamp. No request body. Requires an Idempotency-Key (UUID); see Clock In.");

        me.MapGet("/requests/{requestKey:guid}", GetRequest)
            .WithSummary("Read-only reconciliation: the committed attendance request for this Idempotency-Key, or 404 if none is visible at this moment (an earlier request may still be in flight).");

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

    private static async Task<IResult> ClockIn(HttpContext context, ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        if (!IdempotencyKeyHeader.TryRead(context.Request, out var requestKey))
        {
            return ApiProblems.IdempotencyKeyInvalid();
        }

        var result = await attendance.ClockInAsync(current.Required, requestKey, cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Error.ToProblem();
        }

        MarkReplay(context, result.Value);
        return TypedResults.Created($"/api/attendance/me/shifts/{result.Value.Shift.Id}", result.Value.Shift);
    }

    private static async Task<IResult> ClockOut(Guid shiftId, HttpContext context, ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        if (!IdempotencyKeyHeader.TryRead(context.Request, out var requestKey))
        {
            return ApiProblems.IdempotencyKeyInvalid();
        }

        var result = await attendance.ClockOutAsync(current.Required, shiftId, requestKey, cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Error.ToProblem();
        }

        MarkReplay(context, result.Value);
        return TypedResults.Ok(result.Value.Shift);
    }

    private static async Task<IResult> GetRequest(Guid requestKey, ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        var result = await attendance.GetRequestAsync(current.Required, requestKey, cancellationToken);
        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    /// <summary>A replay returns the original success status with the current representation of the affected shift.</summary>
    private static void MarkReplay(HttpContext context, AttendanceMutationResult result)
    {
        if (result.Replayed)
        {
            context.Response.Headers[IdempotencyKeyHeader.ReplayedHeaderName] = "true";
        }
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
