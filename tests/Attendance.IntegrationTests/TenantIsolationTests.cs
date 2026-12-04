using System.Net;
using Attendance.Domain.Employees;
using Attendance.IntegrationTests.Infrastructure;

namespace Attendance.IntegrationTests;

[Collection(ApiFixtureDefinition.Name)]
public sealed class TenantIsolationTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task Employee_cannot_clock_out_another_employees_shift_in_same_or_other_company()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var companyB = await Factory.CreateCompanyAsync();
        var (owner, ownerEmployee) = await SignInNewAsync(companyA);
        var (colleague, _) = await SignInNewAsync(companyA);
        var (outsider, _) = await SignInNewAsync(companyB);
        var shiftId = await ClockInAsync(owner);

        using var sameCompany = await colleague.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");
        using var otherCompany = await outsider.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out");

        await AssertProblemAsync(sameCompany, HttpStatusCode.NotFound, "attendance.shift_not_found");
        await AssertProblemAsync(otherCompany, HttpStatusCode.NotFound, "attendance.shift_not_found");
        Assert.Null(Assert.Single(await ShiftsOfAsync(ownerEmployee.Id)).ClockOutUtc);
    }

    [Fact]
    public async Task Personal_history_contains_only_own_shifts()
    {
        var company = await Factory.CreateCompanyAsync();
        var (alice, _) = await SignInNewAsync(company);
        var (bob, _) = await SignInNewAsync(company);
        var aliceShift = await ClockInAsync(alice);
        await ClockInAsync(bob);

        var history = await JsonAsync(await alice.GetAsync("/api/attendance/me/shifts"));

        var item = Assert.Single(history.GetProperty("items").EnumerateArray());
        Assert.Equal(aliceShift, item.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Administrator_cannot_see_or_change_employees_of_another_company()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var companyB = await Factory.CreateCompanyAsync();
        var (adminA, _) = await SignInNewAsync(companyA, EmployeeRole.CompanyAdmin);
        var (employeeB, employeeBRecord) = await SignInNewAsync(companyB);
        await ClockInAsync(employeeB);

        using var get = await adminA.GetAsync($"/api/employees/{employeeBRecord.Id}");
        using var deactivate = await adminA.PostAsync($"/api/employees/{employeeBRecord.Id}/deactivate");
        using var history = await adminA.GetAsync($"/api/attendance/shifts?employeeId={employeeBRecord.Id}");

        await AssertProblemAsync(get, HttpStatusCode.NotFound, "employee.not_found");
        await AssertProblemAsync(deactivate, HttpStatusCode.NotFound, "employee.not_found");
        await AssertProblemAsync(history, HttpStatusCode.NotFound, "employee.not_found");
        Assert.True((await EmployeeAsync(employeeBRecord.Id)).IsActive);

        var list = await JsonAsync(await adminA.GetAsync("/api/employees"));
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), e => e.GetProperty("id").GetGuid() == employeeBRecord.Id);
    }

    [Fact]
    public async Task Company_history_contains_only_the_administrators_company()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var companyB = await Factory.CreateCompanyAsync();
        var (adminA, _) = await SignInNewAsync(companyA, EmployeeRole.CompanyAdmin);
        var (employeeA, employeeARecord) = await SignInNewAsync(companyA);
        var (employeeB, _) = await SignInNewAsync(companyB);
        var shiftA = await ClockInAsync(employeeA);
        await ClockInAsync(employeeB);

        var all = await JsonAsync(await adminA.GetAsync("/api/attendance/shifts"));
        var filtered = await JsonAsync(await adminA.GetAsync($"/api/attendance/shifts?employeeId={employeeARecord.Id}"));

        var item = Assert.Single(all.GetProperty("items").EnumerateArray());
        Assert.Equal(shiftA, item.GetProperty("id").GetGuid());
        Assert.Equal("Test User", item.GetProperty("employeeName").GetString());
        Assert.Equal(1, filtered.GetProperty("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("GET", "/api/employees")]
    [InlineData("POST", "/api/employees")]
    [InlineData("GET", "/api/attendance/shifts")]
    public async Task Regular_employee_cannot_use_administrator_endpoints(string method, string url)
    {
        var company = await Factory.CreateCompanyAsync();
        var (client, _) = await SignInNewAsync(company);

        using var response = method == "GET"
            ? await client.GetAsync(url)
            : await client.PostAsync(url, new { firstName = "Eve", lastName = "Escalation", email = $"eve-{Guid.NewGuid():N}@test.example", initialPassword = "Test-Passw0rd", role = "CompanyAdmin" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
