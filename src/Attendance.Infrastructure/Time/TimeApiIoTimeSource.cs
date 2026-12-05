using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Attendance.Infrastructure.Time;

/// <summary>
/// TimeAPI.io v1 client: <c>GET /api/v1/time/current/zone?timezone=Europe/Zurich</c>.
/// The only source of attendance timestamps. No caching and no local fallback; any failure maps to a
/// 503-class <see cref="TimeErrors"/> value. The request carries no employee data.
/// </summary>
internal sealed partial class TimeApiIoTimeSource(
    HttpClient httpClient,
    IOptions<TimeProviderOptions> options,
    TimeProvider diagnosticsClock,
    TimeProviderMetrics metrics,
    ILogger<TimeApiIoTimeSource> logger) : IExternalTimeSource
{
    public const string SourceName = "timeapi.io";
    internal const string RequestPath = "/api/v1/time/current/zone?timezone=Europe%2FZurich";

    public async Task<Result<AttendanceTimestamp>> GetCurrentTimeAsync(CancellationToken cancellationToken)
    {
        // One bound for the entire operation: all attempts, response body read, parsing and validation.
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(options.Value.TotalTimeout);
        var stopwatch = Stopwatch.StartNew(); // monotonic; measures latency only

        try
        {
            using var response = await httpClient.GetAsync(new Uri(RequestPath, UriKind.Relative), HttpCompletionOption.ResponseContentRead, total.Token);
            var body = await response.Content.ReadAsStringAsync(total.Token);
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Time provider returned HTTP {StatusCode} after {ElapsedMs} ms", (int)response.StatusCode, stopwatch.ElapsedMilliseconds);
                metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.HttpError);
                return TimeErrors.ProviderUnavailable;
            }

            // D4: any Age header (including "Age: 0") means the response came through a cache; reject it.
            // This detects caches that announce themselves; it cannot prove that an accepted response is uncached.
            if (response.Headers.Contains("Age"))
            {
                logger.LogWarning("Time provider response rejected: Age header present (served from a cache)");
                metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.InvalidResponse);
                return TimeErrors.InvalidProviderResponse;
            }

            var parsed = Parse(body);
            if (!parsed.IsSuccess)
            {
                logger.LogWarning("Time provider response rejected: {Reason}", parsed.Error.Message);
                metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.InvalidResponse);
                return TimeErrors.InvalidProviderResponse;
            }

            var timestamp = parsed.Value;
            LogSkewIfLarge(timestamp);
            metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.Success);
            logger.LogInformation("Time provider returned {UtcInstant:O} (offset {OffsetSeconds} s) in {ElapsedMs} ms", timestamp.UtcInstant, timestamp.UtcOffsetSeconds, stopwatch.ElapsedMilliseconds);
            return timestamp;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.Cancelled);
            throw; // The caller cancelled (e.g. client disconnected); not a provider failure.
        }
        // TimeoutRejectedException (per-attempt timeout after the last retry) derives from neither
        // TimeoutException nor OperationCanceledException, so it is listed explicitly.
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or Polly.Timeout.TimeoutRejectedException)
        {
            logger.LogWarning("Time provider timed out after {ElapsedMs} ms", stopwatch.ElapsedMilliseconds);
            metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.Timeout);
            return TimeErrors.ProviderUnavailable;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Time provider request failed after {ElapsedMs} ms", stopwatch.ElapsedMilliseconds);
            metrics.Record(stopwatch.Elapsed, TimeProviderMetrics.Outcome.NetworkError);
            return TimeErrors.ProviderUnavailable;
        }
    }

    /// <summary>
    /// Strict validation of a TimeAPI.io v1 zone response. Rejects missing or ambiguous offsets, unexpected
    /// time zones, internally inconsistent offsets, and offsets that contradict Europe/Zurich tz rules.
    /// </summary>
    internal static Result<AttendanceTimestamp> Parse(string body)
    {
        ZoneResponse? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ZoneResponse>(body);
        }
        catch (JsonException)
        {
            return Invalid("payload is not valid JSON");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.DateTime) || payload.TimeZone is null || payload.UtcOffsetSeconds is null)
        {
            return Invalid("payload is missing date_time, timezone or utc_offset_seconds");
        }

        if (!string.Equals(payload.TimeZone, ZurichTime.TimeZoneId, StringComparison.Ordinal))
        {
            return Invalid($"unexpected timezone '{payload.TimeZone}'");
        }

        if (payload.DateTime.Length > AttendanceTimestamp.MaxProviderValueLength || !ExplicitOffsetPattern().IsMatch(payload.DateTime))
        {
            return Invalid("date_time does not carry an explicit UTC offset");
        }

        if (!DateTimeOffset.TryParse(payload.DateTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var reported))
        {
            return Invalid("date_time is not a valid ISO-8601 timestamp");
        }

        if ((int)reported.Offset.TotalSeconds != payload.UtcOffsetSeconds)
        {
            return Invalid("utc_offset_seconds does not match the offset in date_time");
        }

        var utcInstant = reported.UtcDateTime;
        if (ZurichTime.OffsetAt(utcInstant) != reported.Offset)
        {
            return Invalid("offset contradicts Europe/Zurich time-zone rules for the instant");
        }

        return new AttendanceTimestamp(utcInstant, payload.UtcOffsetSeconds.Value, SourceName, payload.DateTime);
    }

    private void LogSkewIfLarge(AttendanceTimestamp timestamp)
    {
        // Diagnostics only: the server clock never rejects, replaces or adjusts an attendance timestamp.
        var skew = timestamp.UtcInstant - diagnosticsClock.GetUtcNow().UtcDateTime;
        if (skew.Duration() > options.Value.SkewWarningThreshold)
        {
            logger.LogWarning("Clock skew between time provider and server is {SkewSeconds} s (threshold {ThresholdSeconds} s); provider value used unchanged",
                skew.TotalSeconds, options.Value.SkewWarningThreshold.TotalSeconds);
        }
    }

    private static DomainError Invalid(string reason) => new("time.provider_invalid_response", reason, ErrorKind.Unavailable);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOffsetPattern();

    private sealed record ZoneResponse(
        [property: JsonPropertyName("date_time")] string? DateTime,
        [property: JsonPropertyName("timezone")] string? TimeZone,
        [property: JsonPropertyName("utc_offset_seconds")] int? UtcOffsetSeconds);
}
