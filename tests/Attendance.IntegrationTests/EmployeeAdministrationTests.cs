using System.Net;
using Attendance.Domain.Employees;
using Attendance.IntegrationTests.Infrastructure;

namespace Attendance.IntegrationTests;

[Collection(ApiFixtureDefinition.Name)]
public sealed class EmployeeAdministrationTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task Administrator_creates_regular_employee_and_role_field_is_ignored()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);
        var email = $"new-{Guid.NewGuid():N}@test.example";

        using var response = await admin.PostAsync("/api/employees",
            new { firstName = " Mia ", lastName = "Keller", email, initialPassword = "Fresh-Passw0rd", role = "CompanyAdmin" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("Employee", body.GetProperty("role").GetString());
        Assert.Equal("Mia", body.GetProperty("firstName").GetString());
        Assert.True(body.GetProperty("isActive").GetBoolean());
        var created = await EmployeeAsync(body.GetProperty("id").GetGuid());
        Assert.Equal(company, created.CompanyId);
        Assert.Equal(EmployeeRole.Employee, created.Role);
        Assert.False(body.TryGetProperty("passwordHash", out _));

        using var newClient = Factory.CreateApiClient();
        using var login = await newClient.LoginAsync(email, "Fresh-Passw0rd");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task Duplicate_email_is_rejected_case_insensitively()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);
        var existing = await Factory.CreateEmployeeAsync(company);

        using var response = await admin.PostAsync("/api/employees",
            new { firstName = "Dup", lastName = "Licate", email = existing.Email.ToUpperInvariant(), initialPassword = "Fresh-Passw0rd" });

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "employee.email_taken");
    }

    [Theory]
    [InlineData("", "Keller", "valid@test.example", "Fresh-Passw0rd", "request.invalid")]
    [InlineData("Mia", "Keller", "not-an-email", "Fresh-Passw0rd", "request.invalid")]
    [InlineData("Mia", "Keller", "weak@test.example", "short", "employee.invalid_credentials_policy")]
    public async Task Invalid_create_requests_return_validation_problems(string firstName, string lastName, string email, string password, string code)
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);
        var uniqueEmail = email.Contains('@', StringComparison.Ordinal) ? $"{Guid.NewGuid():N}{email}" : email;

        using var response = await admin.PostAsync("/api/employees", new { firstName, lastName, email = uniqueEmail, initialPassword = password });

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task Deactivation_is_blocked_while_a_shift_is_open_then_succeeds_and_revokes_access()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);
        var (client, employee) = await SignInNewAsync(company);
        var shiftId = await ClockInAsync(client);

        using (var blocked = await admin.PostAsync($"/api/employees/{employee.Id}/deactivate"))
        {
            await AssertProblemAsync(blocked, HttpStatusCode.Conflict, "employee.has_open_shift");
        }

        Assert.True((await EmployeeAsync(employee.Id)).IsActive);
        await ClockOutAsync(client, shiftId);

        using (var deactivated = await admin.PostAsync($"/api/employees/{employee.Id}/deactivate"))
        {
            Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
            Assert.False((await JsonAsync(deactivated)).GetProperty("isActive").GetBoolean());
        }

        // Existing session no longer works, attendance cannot change, and login is refused.
        using (var current = await client.GetAsync("/api/attendance/me/current"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, current.StatusCode);
        }

        using var fresh = Factory.CreateApiClient();
        using var login = await fresh.LoginAsync(employee.Email, employee.Password);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        // Idempotent: repeating the deactivation succeeds without changes; nothing is deleted.
        using var again = await admin.PostAsync($"/api/employees/{employee.Id}/deactivate");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(await ShiftsOfAsync(employee.Id));

        var activeOnly = await JsonAsync(await admin.GetAsync("/api/employees?includeInactive=false"));
        Assert.DoesNotContain(activeOnly.GetProperty("items").EnumerateArray(), e => e.GetProperty("id").GetGuid() == employee.Id);
        var everyone = await JsonAsync(await admin.GetAsync("/api/employees"));
        Assert.Contains(everyone.GetProperty("items").EnumerateArray(), e => e.GetProperty("id").GetGuid() == employee.Id);
    }

    [Theory]
    [InlineData("/api/attendance/shifts?employeeId=abc")]       // review finding: binding failure (was 500)
    [InlineData("/api/employees?page=2147483647&pageSize=100")] // review finding: offset overflow (was 500)
    public async Task Malformed_administrator_queries_return_validation_problem(string url)
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);

        using var response = await admin.GetAsync(url);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
    }

    [Fact]
    public async Task Malformed_json_body_returns_validation_problem()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
        {
            Content = new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-XSRF-TOKEN", admin.AntiforgeryToken);

        using var response = await admin.Http.SendAsync(request);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
    }

    [Fact]
    public async Task Api_responses_are_not_cacheable_and_carry_security_headers()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, _) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);

        using var response = await admin.GetAsync("/api/employees");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store expected");
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task Administrator_cannot_deactivate_themselves()
    {
        var company = await Factory.CreateCompanyAsync();
        var (admin, adminRecord) = await SignInNewAsync(company, EmployeeRole.CompanyAdmin);

        using var response = await admin.PostAsync($"/api/employees/{adminRecord.Id}/deactivate");

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "employee.cannot_deactivate_self");
        Assert.True((await EmployeeAsync(adminRecord.Id)).IsActive);
    }
}
