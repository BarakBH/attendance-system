using System.Diagnostics.Metrics;
using System.Net;
using Attendance.Infrastructure.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using static Attendance.UnitTests.Time.TimeSourceHarness;

namespace Attendance.UnitTests.Time;

/// <summary>
/// D15: exactly one duration measurement per complete provider operation (all retries included), tagged only with a
/// bounded outcome. Uses the production registration, so the meter is wired exactly as in the API.
/// </summary>
public sealed class TimeProviderMetricsTests
{
    private const string Valid = """{"date_time":"2026-12-05T08:10:22.464661+01:00","timezone":"Europe/Zurich","utc_offset_seconds":3600}""";

    private static MetricCollector<double> Collect(TimeSourceHarness harness) =>
        new(harness.Services.GetRequiredService<IMeterFactory>(), TimeProviderMetrics.MeterName, TimeProviderMetrics.DurationInstrument);

    private static CollectedMeasurement<double> Single(MetricCollector<double> collector, string expectedOutcome)
    {
        var measurement = Assert.Single(collector.GetMeasurementSnapshot());
        Assert.Equal(expectedOutcome, measurement.Tags["outcome"]);
        Assert.Equal(["outcome"], measurement.Tags.Keys); // no other dimensions: no URL, status text, IDs or messages
        Assert.True(measurement.Value >= 0);
        return measurement;
    }

    [Fact]
    public async Task Success_is_recorded_once_with_its_duration()
    {
        using var harness = new TimeSourceHarness((_, _) => Task.FromResult(Json(Valid)));
        using var collector = Collect(harness);

        Assert.True((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        Single(collector, TimeProviderMetrics.Outcome.Success);
    }

    [Fact]
    public async Task Retried_http_errors_are_one_measurement_covering_all_attempts()
    {
        using var harness = new TimeSourceHarness((_, _) => Task.FromResult(Json("busy", HttpStatusCode.BadGateway)));
        using var collector = Collect(harness);

        Assert.False((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        Assert.Equal(2, harness.Handler.Calls); // first attempt + one retry
        Single(collector, TimeProviderMetrics.Outcome.HttpError);
    }

    [Fact]
    public async Task Network_errors_are_classified()
    {
        using var harness = new TimeSourceHarness((_, _) => throw new HttpRequestException("connection refused"));
        using var collector = Collect(harness);

        Assert.False((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        Single(collector, TimeProviderMetrics.Outcome.NetworkError);
    }

    [Theory]
    [InlineData("""{"date_time":"2026-12-05T08:10:22","timezone":"Europe/Zurich","utc_offset_seconds":3600}""")]
    [InlineData("not json")]
    public async Task Invalid_payloads_are_classified(string body)
    {
        using var harness = new TimeSourceHarness((_, _) => Task.FromResult(Json(body)));
        using var collector = Collect(harness);

        Assert.False((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        Single(collector, TimeProviderMetrics.Outcome.InvalidResponse);
    }

    [Fact]
    public async Task Cached_responses_are_classified_as_invalid()
    {
        using var harness = new TimeSourceHarness((_, _) =>
        {
            var response = Json(Valid);
            response.Headers.Add("Age", "0");
            return Task.FromResult(response);
        });
        using var collector = Collect(harness);

        Assert.False((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        Single(collector, TimeProviderMetrics.Outcome.InvalidResponse);
    }

    [Fact]
    public async Task Timeouts_are_classified_and_bounded()
    {
        using var harness = new TimeSourceHarness(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Json(Valid);
        });
        using var collector = Collect(harness);

        Assert.False((await harness.Source.GetCurrentTimeAsync(CancellationToken.None)).IsSuccess);

        var measurement = Single(collector, TimeProviderMetrics.Outcome.Timeout);
        Assert.True(measurement.Value < 5, $"duration {measurement.Value} s exceeds the configured bound"); // harness total timeout: 1.5 s
    }

    [Fact]
    public async Task Caller_cancellation_is_recorded_as_cancelled_not_as_a_failure()
    {
        using var harness = new TimeSourceHarness(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return Json(Valid);
        });
        using var collector = Collect(harness);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Source.GetCurrentTimeAsync(cts.Token));

        Single(collector, TimeProviderMetrics.Outcome.Cancelled);
    }
}
