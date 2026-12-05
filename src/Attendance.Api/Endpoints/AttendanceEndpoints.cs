using Attendance.Api.Errors;
using Attendance.Api.Security;
using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Attendance.Domain.Common;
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

        group.MapGet("/summary", GetCompanySummary)
            .RequireAuthorization(Policies.CompanyAdmin)
            .WithSummary("Per-employee totals for shifts whose clock-in falls in the Europe/Zurich date range (administrators). 'from' and 'to' are required (at most 366 days); optional employeeId. Worked time is the exact UTC duration of closed shifts, rounded down to seconds once; open shifts are counted separately.");

        return api;
    }

    private static async Task<IResult> GetCurrent(ICurrentEmployeeAccessor current, IAttendanceQueries queries, CancellationToken cancellationToken)
    {
        var employee = current.Required;
        return TypedResults.Ok(await queries.GetCurrentAsync(employee.CompanyId, employee.EmployeeId, cancellationToken));
    }

    private static Task<IResult> ClockIn(
        HttpContext context, ICurrentEmployeeAccessor current, AttendanceService attendance, AttendanceMetrics metrics, CancellationToken cancellationToken) =>
        MutateAsync(context, metrics, AttendanceMetrics.Operation.ClockIn,
            key => attendance.ClockInAsync(current.Required, key, cancellationToken),
            shift => TypedResults.Created($"/api/attendance/me/shifts/{shift.Id}", shift),
            cancellationToken);

    private static Task<IResult> ClockOut(
        Guid shiftId, HttpContext context, ICurrentEmployeeAccessor current, AttendanceService attendance, AttendanceMetrics metrics, CancellationToken cancellationToken) =>
        MutateAsync(context, metrics, AttendanceMetrics.Operation.ClockOut,
            key => attendance.ClockOutAsync(current.Required, shiftId, key, cancellationToken),
            shift => TypedResults.Ok(shift),
            cancellationToken);

    /// <summary>
    /// Shared Clock In / Clock Out flow: Idempotency-Key validation, the use case, replay marking and exactly one
    /// metric measurement per request (D15). A replay returns the original success status with the current shift.
    /// </summary>
    private static async Task<IResult> MutateAsync(
        HttpContext context,
        AttendanceMetrics metrics,
        string operation,
        Func<Guid, Task<Result<AttendanceMutationResult>>> execute,
        Func<ShiftDto, IResult> success,
        CancellationToken cancellationToken)
    {
        if (!IdempotencyKeyHeader.TryRead(context.Request, out var requestKey))
        {
            metrics.Failed(operation, ApiProblems.IdempotencyKeyInvalid);
            return ApiProblems.IdempotencyKeyInvalid.ToProblem();
        }

        Result<AttendanceMutationResult> result;
        try
        {
            result = await execute(requestKey);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            metrics.Cancelled(operation); // the client went away; not a failure of the system
            throw;
        }

        if (!result.IsSuccess)
        {
            metrics.Failed(operation, result.Error);
            return result.Error.ToProblem();
        }

        metrics.Succeeded(operation, result.Value);
        if (result.Value.Replayed)
        {
            context.Response.Headers[IdempotencyKeyHeader.ReplayedHeaderName] = "true";
        }

        return success(result.Value.Shift);
    }

    private static async Task<IResult> GetRequest(Guid requestKey, ICurrentEmployeeAccessor current, AttendanceService attendance, CancellationToken cancellationToken)
    {
        var result = await attendance.GetRequestAsync(current.Required, requestKey, cancellationToken);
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

    private static async Task<IResult> GetCompanySummary(
        Guid? employeeId, DateOnly? from, DateOnly? to,
        ICurrentEmployeeAccessor current, IAttendanceQueries queries, IEmployeeDirectory directory, CancellationToken cancellationToken)
    {
        var query = SummaryQuery.Create(from, to);
        if (!query.IsSuccess)
        {
            return query.Error.ToProblem();
        }

        var admin = current.Required;
        if (employeeId is { } id && !await directory.ExistsAsync(admin.CompanyId, id, cancellationToken))
        {
            return EmployeeErrors.NotFound.ToProblem(); // same response for unknown and other-company employees
        }

        return TypedResults.Ok(await queries.GetCompanySummaryAsync(admin.CompanyId, employeeId, query.Value, cancellationToken));
    }
}
