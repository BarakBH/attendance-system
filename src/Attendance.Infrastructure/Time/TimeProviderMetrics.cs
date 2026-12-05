using System.Diagnostics.Metrics;

namespace Attendance.Infrastructure.Time;

/// <summary>
/// Duration and outcome of complete time-provider operations (DECISIONS D15): all attempts, the body read, parsing and
/// validation. Per-attempt HTTP latency is already available from the built-in <c>http.client.request.duration</c>.
/// The only dimension is a bounded <c>outcome</c>; no URLs, payloads or exception messages are recorded.
/// </summary>
internal sealed class TimeProviderMetrics
{
    public const string MeterName = "Attendance.TimeProvider";
    public const string DurationInstrument = "attendance.time_provider.duration";

    private readonly Histogram<double> _duration;

    public TimeProviderMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _duration = meter.CreateHistogram(
            DurationInstrument,
            unit: "s",
            description: "Duration of a complete external time-provider operation, including retries and validation.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 0.75, 1, 2, 3, 5] });
    }

    public void Record(TimeSpan elapsed, string outcome) =>
        _duration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>The complete, bounded set of <c>outcome</c> values.</summary>
    public static class Outcome
    {
        public const string Success = "success";
        public const string Timeout = "timeout";
        public const string HttpError = "http_error";
        public const string NetworkError = "network_error";
        public const string InvalidResponse = "invalid_response";
        public const string Cancelled = "cancelled";
    }
}
