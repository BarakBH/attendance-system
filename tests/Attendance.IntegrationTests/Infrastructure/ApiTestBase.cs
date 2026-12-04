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
    }

    protected ApiFactory Factory { get; }

    protected FakeExternalTimeSource Time => Factory.Time;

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

    protected static async Task<Guid> ClockInAsync(ApiClient client)
    {
        using var response = await client.PostAsync("/api/attendance/me/clock-in");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    protected static async Task ClockOutAsync(ApiClient client, Guid shiftId)
    {
        using var response = await client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    protected static DateTime Utc(int year, int month, int day, int hour, int minute, int second = 0) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);
}
