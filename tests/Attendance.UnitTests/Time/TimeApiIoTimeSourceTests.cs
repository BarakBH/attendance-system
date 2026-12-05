using System.Diagnostics;
using System.Net;
using Attendance.Application.Time;
using Microsoft.Extensions.Logging;
using static Attendance.UnitTests.Time.TimeSourceHarness;

namespace Attendance.UnitTests.Time;

public sealed class TimeApiIoTimeSourceTests
{
    private const string WinterValue = "2026-12-05T08:10:22.464661+01:00";

    private static Task<HttpResponseMessage> Respond(HttpResponseMessage message) => Task.FromResult(message);

    [Fact]
    public async Task Valid_response_is_normalized_to_utc_and_preserves_provider_data()
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(ZoneBody(WinterValue, 3600))));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        var ts = result.Value;
        Assert.Equal(new DateTime(2026, 12, 5, 7, 10, 22, DateTimeKind.Utc).AddTicks(4646610), ts.UtcInstant);
        Assert.Equal(DateTimeKind.Utc, ts.UtcInstant.Kind);
        Assert.Equal(3600, ts.UtcOffsetSeconds);
        Assert.Equal("timeapi.io", ts.Source);
        Assert.Equal(WinterValue, ts.ProviderValue);
        Assert.Equal("/api/v1/time/current/zone?timezone=Europe%2FZurich", harness.Handler.LastRequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task Summer_offset_is_accepted_when_it_matches_tz_rules()
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(ZoneBody("2026-07-15T14:00:00.000001+02:00", 7200))),
            serverNow: new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc).AddTicks(10), result.Value.UtcInstant);
    }

    [Theory]
    [InlineData("2026-12-05T08:10:22.464661", 3600, "Europe/Zurich")]          // missing offset (legacy-style local time)
    [InlineData("2026-12-05T08:10:22.464661+01:00", 3600, "Europe/Berlin")]    // unexpected timezone
    [InlineData("2026-12-05T08:10:22.464661+01:00", 7200, "Europe/Zurich")]    // utc_offset_seconds contradicts date_time
    [InlineData("2026-12-05T09:10:22.464661+02:00", 7200, "Europe/Zurich")]    // +02:00 in December contradicts tz rules
    [InlineData("05.12.2026 08:10:22 +01:00", 3600, "Europe/Zurich")]          // non-ISO format
    [InlineData("2026-13-45T08:10:22+01:00", 3600, "Europe/Zurich")]           // impossible date
    public async Task Invalid_timestamps_are_rejected(string dateTime, int offset, string timezone)
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(ZoneBody(dateTime, offset, timezone))));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.InvalidProviderResponse, result.Error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"date_time":"2026-12-05T08:10:22+01:00","timezone":"Europe/Zurich"}""")]
    [InlineData("null")]
    public async Task Malformed_payloads_are_rejected(string body)
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(body)));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.InvalidProviderResponse, result.Error);
    }

    [Theory]
    [InlineData(0)]   // regression: "Age: 0" was previously accepted
    [InlineData(1)]
    [InlineData(42)]
    public async Task Any_age_header_is_rejected_as_cached(int ageSeconds)
    {
        using var harness = new TimeSourceHarness((_, _) =>
        {
            var response = Json(ZoneBody(WinterValue, 3600));
            response.Headers.Age = TimeSpan.FromSeconds(ageSeconds);
            return Respond(response);
        });

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.InvalidProviderResponse, result.Error);
    }

    [Fact]
    public async Task Transient_502_is_retried_once_and_then_succeeds()
    {
        using var harness = new TimeSourceHarness((call, _) =>
            Respond(call == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json(ZoneBody(WinterValue, 3600))));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, harness.Handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Persistent_transient_failure_is_unavailable_after_bounded_retries(HttpStatusCode status)
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(new HttpResponseMessage(status)));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.Equal(2, harness.Handler.Calls); // 1 attempt + 1 retry
    }

    [Fact]
    public async Task Non_transient_client_error_is_not_retried()
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(new HttpResponseMessage(HttpStatusCode.BadRequest)));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.Equal(1, harness.Handler.Calls);
    }

    [Fact]
    public async Task Network_failure_is_unavailable()
    {
        using var harness = new TimeSourceHarness((_, _) => throw new HttpRequestException("connection refused"));

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
    }

    [Fact]
    public async Task Hanging_provider_is_bounded_by_attempt_and_total_timeouts()
    {
        using var harness = new TimeSourceHarness(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Json(ZoneBody(WinterValue, 3600));
        });
        var stopwatch = Stopwatch.StartNew();

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task Stalled_response_body_is_bounded_by_total_timeout()
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent() }));
        var stopwatch = Stopwatch.StartNew();

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
        // Pins the documented behaviour (D5): the per-attempt timeout ends when the headers arrive; the body is
        // buffered after the resilience pipeline, so a stalled body is bounded only by the total timeout and never retried.
        Assert.Equal(1, harness.Handler.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_and_is_not_reported_as_provider_failure()
    {
        using var harness = new TimeSourceHarness(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Json(ZoneBody(WinterValue, 3600));
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Source.GetCurrentTimeAsync(cts.Token));
    }

    [Fact]
    public async Task Large_server_clock_skew_logs_warning_but_keeps_provider_value()
    {
        var serverNow = new DateTimeOffset(2026, 12, 5, 7, 30, 0, TimeSpan.Zero); // ~20 minutes ahead of the provider
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(ZoneBody(WinterValue, 3600))), serverNow);

        var result = await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(new DateTime(2026, 12, 5, 7, 10, 22, DateTimeKind.Utc).AddTicks(4646610), result.Value.UtcInstant);
        Assert.Contains(harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("skew", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Small_skew_does_not_log_warning()
    {
        using var harness = new TimeSourceHarness((_, _) => Respond(Json(ZoneBody(WinterValue, 3600))));

        await harness.Source.GetCurrentTimeAsync(CancellationToken.None);

        Assert.DoesNotContain(harness.Logs.Entries, e => e.Message.Contains("skew", StringComparison.OrdinalIgnoreCase));
    }
}
