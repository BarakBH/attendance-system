using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Attendance.Domain.Attendance;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>Common helpers. xUnit creates one instance per test, so the fake time source is reset for every test.</summary>
public abstract class ApiTestBase
{
    protected ApiTestBase(ApiFactory factory)
    {
        Factory = factory;
        factory.Time.Reset();
        factory.Commands.Reset();
    }

    protected ApiFactory Factory { get; }

    protected FakeExternalTimeSource Time => Factory.Time;

    protected TestCommandInterceptor Commands => Factory.Commands;

    /// <summary>Ledger rows of an employee, read directly from the database.</summary>
    private protected async Task<List<AttendanceRequest>> LedgerOfAsync(Guid employeeId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        return await db.AttendanceRequests.AsNoTracking().Where(r => r.EmployeeId == employeeId).ToListAsync();
    }

    protected async Task<(ApiClient Client, TestEmployee Employee)> SignInNewAsync(Guid companyId, EmployeeRole role = EmployeeRole.Employee)
    {
        var employee = await Factory.CreateEmployeeAsync(companyId, role);
        var client = await SignInAsync(employee);
        return (client, employee);
    }

    protected async Task<ApiClient> SignInAsync(TestEmployee employee)
    {
        var client = Factory.CreateApiClient();
        using var login = await client.LoginAsync(employee.Email, employee.Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return client;
    }

    protected async Task<List<WorkShift>> ShiftsOfAsync(Guid employeeId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        return await db.WorkShifts.AsNoTracking().Where(s => s.EmployeeId == employeeId).OrderBy(s => s.ClockInUtc).ToListAsync();
    }

    protected async Task<Employee> EmployeeAsync(Guid employeeId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        return await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
    }

    protected static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    protected static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"Expected {(int)status} but got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    protected static async Task<Guid> ClockInAsync(ApiClient client, Guid? idempotencyKey = null)
    {
        using var response = await client.ClockInAsync(idempotencyKey);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    protected static async Task ClockOutAsync(ApiClient client, Guid shiftId, Guid? idempotencyKey = null)
    {
        using var response = await client.ClockOutAsync(shiftId, idempotencyKey);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    protected static bool IsReplay(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Idempotent-Replayed", out var values) && values.Single() == "true";

    protected static DateTime Utc(int year, int month, int day, int hour, int minute, int second = 0) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);
}
