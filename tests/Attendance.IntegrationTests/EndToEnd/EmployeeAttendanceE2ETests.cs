using System.Text.RegularExpressions;
using Attendance.Application.Time;
using Attendance.Application.Attendance;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Attendance.IntegrationTests.EndToEnd;

/// <summary>Scenarios 1, 2 and 6: the employee attendance flow, lost responses and provider failure.</summary>
public sealed class EmployeeAttendanceE2ETests(BrowserFixture fixture) : BrowserTestBase(fixture)
{
    private const string ClockInUrl = "**/api/attendance/me/clock-in";
    private const string ClockOutUrl = "**/api/attendance/me/shifts/*/clock-out";
    private const string LookupUrl = "**/api/attendance/me/requests/*";

    [Fact(Explicit = true)]
    public async Task Employee_signs_in_clocks_in_and_out_and_sees_the_shift_in_history()
    {
        var employee = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());
        var page = await NewPageAsync();
        await SignInAsync(page, employee.Email);
        await Expect(page.GetByText("You are not clocked in.")).ToBeVisibleAsync();
        await Expect(page.GetByText("No shifts recorded yet.", new() { Exact = false })).ToBeVisibleAsync();

        await Button(page, "Clock in").ClickAsync();
        await Expect(page.GetByText(new Regex("^Clocked in at .+ external Zurich time service"))).ToBeVisibleAsync();
        await Expect(page.GetByText("Shift started")).ToBeVisibleAsync();

        await Button(page, "Clock out").ClickAsync();
        await Expect(page.GetByText(new Regex("^Clocked out at "))).ToBeVisibleAsync();
        await Expect(page.GetByText("You are not clocked in.")).ToBeVisibleAsync();

        // History row with the server's Zurich values and the UTC-based duration (the fake provider is 1 min apart).
        var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Closed" });
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row).ToContainTextAsync("1 min 00 s");
        await Expect(row).ToContainTextAsync("UTC+01:00");

        var shift = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.NotNull(shift.ClockOutUtc);
        Assert.Equal("fake-provider", shift.ClockInSource);
        Assert.Equal(2, Time.Calls);
    }

    [Fact(Explicit = true)]
    public async Task Committed_clock_in_with_lost_response_is_reconciled_after_reload_without_a_duplicate()
    {
        var employee = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());
        var page = await NewPageAsync();
        await SignInAsync(page, employee.Email);
        var posts = CountPosts(page, "/api/attendance/me/clock-in");

        // The server commits the Clock In, but the response never reaches the browser; the read-only lookup is down too.
        await page.RouteAsync(ClockInUrl, async route =>
        {
            await route.FetchAsync();
            await route.AbortAsync();
        }, new() { Times = 1 });
        await page.RouteAsync(LookupUrl, route => route.AbortAsync(), new() { Times = 1 });

        await Button(page, "Clock in").ClickAsync();
        await Expect(page.GetByText("Your earlier Clock In could not be confirmed.")).ToBeVisibleAsync();
        await Expect(page.GetByText("The server could not be reached to check it.", new() { Exact = false })).ToBeVisibleAsync();
        Assert.Single(await ShiftsOfAsync(employee.Id)); // it really committed

        // A reload finds the stored operation and confirms it with the read-only lookup; nothing is resent.
        await page.ReloadAsync();
        await Expect(page.GetByText(new Regex("^Clocked in at "))).ToBeVisibleAsync();
        await Expect(page.GetByText("could not be confirmed", new() { Exact = false })).ToHaveCountAsync(0);
        await Expect(Button(page, "Clock out")).ToBeVisibleAsync();

        Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(1, posts());
        Assert.Equal(1, Time.Calls);
    }

    [Fact(Explicit = true)]
    public async Task Explicit_same_key_retry_of_a_committed_clock_out_replays_without_changing_the_record()
    {
        var employee = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());
        var page = await NewPageAsync();
        await SignInAsync(page, employee.Email);
        await Button(page, "Clock in").ClickAsync();
        await Expect(Button(page, "Clock out")).ToBeVisibleAsync();

        var keys = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && request.Url.EndsWith("/clock-out", StringComparison.Ordinal))
            {
                keys.Add(request.Headers["idempotency-key"]);
            }
        };
        await page.RouteAsync(ClockOutUrl, async route =>
        {
            await route.FetchAsync();
            await route.AbortAsync();
        }, new() { Times = 1 });
        await page.RouteAsync(LookupUrl, route => route.AbortAsync(), new() { Times = 1 });

        await Button(page, "Clock out").ClickAsync();
        var retry = Button(page, "Retry Clock Out (same request)");
        await Expect(retry).ToBeVisibleAsync();
        var committed = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.NotNull(committed.ClockOutUtc);

        var replay = await page.RunAndWaitForResponseAsync(() => retry.ClickAsync(), r => r.Url.EndsWith("/clock-out", StringComparison.Ordinal));
        Assert.Equal(200, replay.Status);
        Assert.Equal("true", await replay.HeaderValueAsync("idempotent-replayed"));
        await Expect(page.GetByText(new Regex("^Clocked out at "))).ToBeVisibleAsync();

        var after = Assert.Single(await ShiftsOfAsync(employee.Id));
        Assert.Equal(committed.ClockOutUtc, after.ClockOutUtc); // the replay did not change the recorded timestamp
        Assert.Equal(committed.ClockOutProviderValue, after.ClockOutProviderValue);
        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
        Assert.Single(await LedgerOfAsync(employee.Id), r => r.Operation == AttendanceOperation.ClockOut);
        Assert.Equal(2, Time.Calls); // Clock In + the original Clock Out; the replay never called the provider
    }

    [Fact(Explicit = true)]
    public async Task Provider_failure_records_nothing_and_the_next_attempt_succeeds()
    {
        var employee = await Host.CreateEmployeeAsync(await Host.CreateCompanyAsync());
        var page = await NewPageAsync();
        await SignInAsync(page, employee.Email);
        Time.FailWith(TimeErrors.ProviderUnavailable);

        await Button(page, "Clock in").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("so nothing was recorded");
        await Expect(page.GetByText("You are not clocked in.")).ToBeVisibleAsync();
        await Expect(page.GetByText("could not be confirmed", new() { Exact = false })).ToHaveCountAsync(0); // a definite failure
        Assert.Empty(await ShiftsOfAsync(employee.Id));

        Time.Reset();
        await Button(page, "Clock in").ClickAsync();
        await Expect(page.GetByText(new Regex("^Clocked in at "))).ToBeVisibleAsync();
        Assert.Single(await ShiftsOfAsync(employee.Id));
    }

    private static Func<int> CountPosts(IPage page, string path)
    {
        var count = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && new Uri(request.Url).AbsolutePath == path)
            {
                Interlocked.Increment(ref count);
            }
        };
        return () => Volatile.Read(ref count);
    }
}
