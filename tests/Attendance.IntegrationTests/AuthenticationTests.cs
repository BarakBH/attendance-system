using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Attendance.IntegrationTests.Infrastructure;

namespace Attendance.IntegrationTests;

[Collection(ApiFixtureDefinition.Name)]
public sealed class AuthenticationTests(ApiFactory factory)
{
    [Fact]
    public async Task Login_issues_cookie_and_me_returns_own_profile()
    {
        var companyId = await factory.CreateCompanyAsync();
        var employee = await factory.CreateEmployeeAsync(companyId);
        using var client = factory.CreateApiClient();

        var login = await client.LoginAsync(employee.Email, employee.Password);
        var me = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith("attendance.auth=", StringComparison.Ordinal)
            && c.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var profile = await me.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(employee.Id, profile.GetProperty("employeeId").GetGuid());
        Assert.Equal(companyId, profile.GetProperty("companyId").GetGuid());
        Assert.Equal("Employee", profile.GetProperty("role").GetString());
        Assert.False(profile.TryGetProperty("passwordHash", out _));
    }

    [Fact]
    public async Task Wrong_password_and_unknown_email_return_identical_generic_401()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();

        var wrongPassword = await client.LoginAsync(employee.Email, "Wrong-Passw0rd");
        var unknownEmail = await client.LoginAsync("missing@test.example", employee.Password);

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        Assert.Equal(await ProblemCode(wrongPassword), await ProblemCode(unknownEmail));
    }

    [Fact]
    public async Task Login_without_antiforgery_token_is_rejected()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();
        await client.RefreshAntiforgeryTokenAsync();

        var response = await client.PostAsync("/api/auth/login", new { email = employee.Email, password = employee.Password }, includeAntiforgeryToken: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("security.antiforgery_invalid", await ProblemCode(response));
    }

    [Fact]
    public async Task Antiforgery_token_issued_before_login_is_rejected_after_login()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();
        await client.RefreshAntiforgeryTokenAsync();
        var anonymousToken = client.AntiforgeryToken;
        await client.LoginAsync(employee.Email, employee.Password);

        client.AntiforgeryToken = anonymousToken;
        var withStaleToken = await client.PostAsync("/api/auth/logout");
        await client.RefreshAntiforgeryTokenAsync();
        var withRefreshedToken = await client.PostAsync("/api/auth/logout");

        Assert.Equal(HttpStatusCode.BadRequest, withStaleToken.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, withRefreshedToken.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_request_returns_401_problem_without_redirect()
    {
        using var client = factory.CreateApiClient();

        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Logout_ends_the_session()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();
        await client.LoginAsync(employee.Email, employee.Password);

        var logout = await client.LogoutAsync();
        var me = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task Inactive_employee_cannot_log_in()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        await factory.DeactivateInDatabaseAsync(employee.Id);
        using var client = factory.CreateApiClient();

        var response = await client.LoginAsync(employee.Email, employee.Password);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("auth.invalid_credentials", await ProblemCode(response));
    }

    [Fact]
    public async Task Cookie_issued_before_deactivation_is_rejected_immediately()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();
        await client.LoginAsync(employee.Email, employee.Password);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);

        await factory.DeactivateInDatabaseAsync(employee.Id);
        var afterDeactivation = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, afterDeactivation.StatusCode);
    }

    [Fact]
    public async Task Account_locks_after_repeated_failures()
    {
        var employee = await factory.CreateEmployeeAsync(await factory.CreateCompanyAsync());
        using var client = factory.CreateApiClient();
        for (var i = 0; i < 5; i++)
        {
            await client.LoginAsync(employee.Email, "Wrong-Passw0rd");
        }

        var correctPassword = await client.LoginAsync(employee.Email, employee.Password);

        Assert.Equal(HttpStatusCode.Unauthorized, correctPassword.StatusCode);
    }

    private static async Task<string?> ProblemCode(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        return problem.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
