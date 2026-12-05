using System.Text.RegularExpressions;
using Attendance.Domain.Employees;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Attendance.IntegrationTests.EndToEnd;

/// <summary>Scenarios 3, 4 and 5: sign-out under failures, administration with immediate deactivation, tenant isolation.</summary>
public sealed class SessionAndAdministrationE2ETests(BrowserFixture fixture) : BrowserTestBase(fixture)
{
    private const string LogoutUrl = "**/api/auth/logout";

    [Fact(Explicit = true)]
    public async Task Unconfirmed_sign_out_never_shows_signed_out_while_the_browser_session_is_still_valid()
    {
        var employee = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());
        var page = await NewPageAsync();
        await SignInAsync(page, employee.Email);
        var panel = page.GetByRole(AriaRole.Alertdialog, new() { Name = "Sign-out could not be confirmed" });

        // (a) The logout request never reaches the server.
        await page.RouteAsync(LogoutUrl, route => route.AbortAsync(), new() { Times = 1 });
        await SignOutButton(page).ClickAsync();
        await Expect(panel).ToContainTextAsync("Your session is still active on this device.");
        Assert.Equal(200, await StatusFromPageAsync(page, "/api/auth/me"));
        Assert.True(await HasAuthCookieAsync(page));
        await page.ReloadAsync();
        await Expect(SignOutButton(page)).ToBeVisibleAsync(); // still signed in, as the panel said

        // (b) The server processes the logout, but its response (with the cookie deletion) never reaches the browser.
        // There is no server-side session store (D3), so the cookie this browser still holds remains valid.
        // (route.FetchAsync would share the context's cookie jar and apply the deletion, so the browser's exact request
        // is forwarded out of band and its response, including Set-Cookie, is discarded.)
        string? serverSetCookie = null;
        await page.RouteAsync(LogoutUrl, async route =>
        {
            serverSetCookie = await ForwardAndDiscardAsync(route.Request);
            await route.AbortAsync();
        }, new() { Times = 1 });
        await SignOutButton(page).ClickAsync();
        await Expect(panel).ToContainTextAsync("Your session is still active on this device."); // shown after the abort
        Assert.Contains("attendance.auth=;", serverSetCookie, StringComparison.Ordinal); // the server did generate the deletion
        Assert.True(await HasAuthCookieAsync(page));
        Assert.Equal(200, await StatusFromPageAsync(page, "/api/auth/me"));

        // Retrying succeeds: the cookie is removed and the session is gone, also after a reload.
        await Button(page, "Try sign-out again").ClickAsync();
        await Expect(SignInButton(page)).ToBeVisibleAsync();
        Assert.False(await HasAuthCookieAsync(page));
        Assert.Equal(401, await StatusFromPageAsync(page, "/api/auth/me"));
        await page.ReloadAsync();
        await Expect(SignInButton(page)).ToBeVisibleAsync();
    }

    /// <summary>Sends the browser's request (same cookies and antiforgery header) to the server; returns its Set-Cookie header.</summary>
    private static async Task<string> ForwardAndDiscardAsync(IRequest browserRequest)
    {
        var headers = await browserRequest.AllHeadersAsync();
        using var handler = new HttpClientHandler
        {
            UseCookies = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator, // test host's self-signed loopback certificate
        };
        using var http = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, browserRequest.Url);
        request.Headers.TryAddWithoutValidation("Cookie", headers["cookie"]);
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", headers["x-xsrf-token"]);
        using var response = await http.SendAsync(request);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        return string.Join("; ", response.Headers.GetValues("Set-Cookie"));
    }

    [Fact(Explicit = true)]
    public async Task Admin_creates_an_employee_who_signs_in_and_deactivation_ends_that_session_on_the_next_request()
    {
        var companyId = await Host.CreateCompanyAsync();
        var admin = await Host.CreateEmployeeAsync(companyId, EmployeeRole.CompanyAdmin);
        var adminPage = await NewPageAsync();
        await SignInAsync(adminPage, admin.Email);
        await adminPage.GetByRole(AriaRole.Link, new() { Name = "Employees" }).ClickAsync();

        // Client-side validation first, then a successful creation.
        await Button(adminPage, "+ New employee").ClickAsync();
        await Button(adminPage, "Create employee").ClickAsync();
        await Expect(adminPage.GetByText("First name is required.")).ToBeVisibleAsync();
        await Expect(adminPage.GetByText("Enter a valid email address.")).ToBeVisibleAsync();

        var email = $"new-{Guid.NewGuid():N}@test.example";
        const string initialPassword = "Initial-Passw0rd";
        await adminPage.GetByLabel("First name").FillAsync("Nora");
        await adminPage.GetByLabel("Last name").FillAsync("Keller");
        await adminPage.GetByLabel("Email").FillAsync(email);
        await adminPage.GetByLabel("Initial password").FillAsync(initialPassword);
        await Button(adminPage, "Create employee").ClickAsync();
        await Expect(adminPage.GetByText("Nora Keller was created", new() { Exact = false })).ToBeVisibleAsync();

        // The new employee signs in in a separate browser session.
        var employeePage = await NewPageAsync();
        await SignInAsync(employeePage, email, initialPassword);
        await Expect(employeePage.GetByText("You are not clocked in.")).ToBeVisibleAsync();

        // The administrator deactivates them.
        var row = adminPage.GetByRole(AriaRole.Row).Filter(new() { HasText = email });
        await row.GetByRole(AriaRole.Button, new() { Name = "Deactivate" }).ClickAsync();
        await row.GetByRole(AriaRole.Button, new() { Name = "Yes, deactivate" }).ClickAsync();
        await Expect(row).ToContainTextAsync("Inactive");

        // The employee's very next authenticated request is rejected; the page returns to sign-in and nothing is recorded.
        await Button(employeePage, "Clock in").ClickAsync();
        await Expect(employeePage.GetByText("Your session has ended. Please sign in again.")).ToBeVisibleAsync();
        Assert.Equal(401, await StatusFromPageAsync(employeePage, "/api/auth/me"));
        Assert.Equal(0, Time.Calls);

        // An inactive account cannot sign in again.
        await employeePage.GetByLabel("Email").FillAsync(email);
        await employeePage.GetByLabel("Password").FillAsync(initialPassword);
        await SignInButton(employeePage).ClickAsync();
        await Expect(employeePage.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
        await Expect(SignOutButton(employeePage)).ToHaveCountAsync(0);
    }

    [Fact(Explicit = true)]
    public async Task Administrator_sees_only_their_company_and_cannot_reach_another_tenants_data()
    {
        var companyA = await Host.CreateCompanyAsync();
        var adminA = await Host.CreateEmployeeAsync(companyA, EmployeeRole.CompanyAdmin);
        var employeeA = await Host.CreateEmployeeAsync(companyA);
        var employeeB = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());

        // Company B has attendance data: its employee clocks in through the UI.
        var pageB = await NewPageAsync();
        await SignInAsync(pageB, employeeB.Email);
        await Button(pageB, "Clock in").ClickAsync();
        await Expect(Button(pageB, "Clock out")).ToBeVisibleAsync();

        var page = await NewPageAsync();
        await SignInAsync(page, adminA.Email);
        await page.GetByRole(AriaRole.Link, new() { Name = "Employees" }).ClickAsync();
        var rows = page.GetByRole(AriaRole.Row).Filter(new() { HasTextRegex = new Regex("@test\\.example") });
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(page.GetByText(employeeA.Email)).ToBeVisibleAsync();
        await Expect(page.GetByText(employeeB.Email)).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Link, new() { Name = "Company attendance" }).ClickAsync();
        await Expect(page.GetByText("No shifts", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(page.GetByText("Clocked in", new() { Exact = true })).ToHaveCountAsync(0);

        // Direct requests from the page with company B's identifiers: all 404, nothing changed.
        var statuses = await page.EvaluateAsync<int[]>(
            """
            async id => {
              const token = (await (await fetch('/api/auth/antiforgery')).json()).requestToken;
              return [
                (await fetch(`/api/employees/${id}`)).status,
                (await fetch(`/api/attendance/shifts?employeeId=${id}`)).status,
                (await fetch(`/api/employees/${id}/deactivate`, { method: 'POST', headers: { 'X-XSRF-TOKEN': token } })).status,
              ];
            }
            """,
            employeeB.Id.ToString());
        Assert.Equal([404, 404, 404], statuses);
        Assert.True(Assert.Single(await ShiftsOfAsync(employeeB.Id)).IsOpen);
    }
}
