using System.Text.RegularExpressions;
using Attendance.Domain.Attendance;
using Attendance.Infrastructure.Persistence;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Attendance.IntegrationTests.EndToEnd;

/// <summary>
/// Base for the explicit browser smoke suite (<c>Category=E2E</c>). Every test gets fresh browser contexts and its own
/// tenant. Locators use roles, labels and visible text; synchronisation relies on Playwright's auto-waiting
/// assertions and awaited responses, never on fixed sleeps. A Playwright trace is kept only when a test fails.
/// </summary>
[Collection(BrowserFixtureDefinition.Name)]
[Trait("Category", "E2E")]
public abstract class BrowserTestBase(BrowserFixture fixture) : IAsyncLifetime
{
    private readonly List<IBrowserContext> _contexts = [];

    protected BrowserApiFactory Host => fixture.Host;

    protected FakeExternalTimeSource Time => fixture.Host.Time;

    public async ValueTask InitializeAsync()
    {
        await fixture.EnsureStartedAsync(); // only for tests that actually run (see BrowserFixture)
        Time.Reset();
    }

    public async ValueTask DisposeAsync()
    {
        var failed = TestContext.Current.TestState?.Result == TestResult.Failed;
        for (var i = 0; i < _contexts.Count; i++)
        {
            var path = failed
                ? Path.Combine(AppContext.BaseDirectory, "playwright-traces", $"{Sanitize(TestContext.Current.Test?.TestDisplayName)}-{i}.zip")
                : null;
            await _contexts[i].Tracing.StopAsync(new TracingStopOptions { Path = path });
            await _contexts[i].DisposeAsync();
        }

        Time.Reset();
        GC.SuppressFinalize(this);
    }

    /// <summary>A new, isolated browser session (its own cookies and storage), traced for failure diagnosis.</summary>
    protected async Task<IPage> NewPageAsync()
    {
        var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = Host.BaseUrl,
            IgnoreHTTPSErrors = true, // the self-signed loopback certificate of the test host
        });
        context.SetDefaultTimeout(15_000);
        await context.Tracing.StartAsync(new TracingStartOptions { Screenshots = true, Snapshots = true });
        _contexts.Add(context);
        return await context.NewPageAsync();
    }

    protected static async Task SignInAsync(IPage page, string email, string password = TestData.Password)
    {
        await page.GotoAsync("/");
        await page.GetByLabel("Email").FillAsync(email);
        await page.GetByLabel("Password").FillAsync(password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
        await Expect(SignOutButton(page)).ToBeVisibleAsync();
    }

    protected static ILocator SignOutButton(IPage page) => page.GetByRole(AriaRole.Button, new() { Name = "Sign out" });

    protected static ILocator SignInButton(IPage page) => page.GetByRole(AriaRole.Button, new() { Name = "Sign in" });

    protected static ILocator Button(IPage page, string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    /// <summary>Status code of a same-origin request issued by the page itself, i.e. with the browser's real cookies.</summary>
    protected static Task<int> StatusFromPageAsync(IPage page, string url) =>
        page.EvaluateAsync<int>("url => fetch(url).then(r => r.status)", url);

    /// <summary>Whether the browser currently holds the authentication cookie.</summary>
    protected static async Task<bool> HasAuthCookieAsync(IPage page) =>
        (await page.Context.CookiesAsync()).Any(c => c.Name == "attendance.auth");

    protected async Task<List<WorkShift>> ShiftsOfAsync(Guid employeeId)
    {
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        return await db.WorkShifts.AsNoTracking().Where(s => s.EmployeeId == employeeId).OrderBy(s => s.ClockInUtc).ToListAsync();
    }

    private protected async Task<List<AttendanceRequest>> LedgerOfAsync(Guid employeeId)
    {
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        return await db.AttendanceRequests.AsNoTracking().Where(r => r.EmployeeId == employeeId).ToListAsync();
    }

    private static string Sanitize(string? name) => Regex.Replace(name ?? "test", @"[^A-Za-z0-9_.-]+", "_");
}
