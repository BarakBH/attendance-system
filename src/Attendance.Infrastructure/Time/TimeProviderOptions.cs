using System.ComponentModel.DataAnnotations;

namespace Attendance.Infrastructure.Time;

/// <summary>External time provider settings (validated at startup).</summary>
public sealed class TimeProviderOptions : IValidatableObject
{
    public const string SectionName = "TimeProvider";

    /// <summary>HTTPS base address of TimeAPI.io.</summary>
    [Required]
    public Uri BaseUrl { get; set; } = new("https://timeapi.io");

    /// <summary>
    /// Timeout for a single HTTP attempt, up to the response headers. The body is buffered after the resilience
    /// pipeline, so a slow or stalled body is bounded only by <see cref="TotalTimeout"/> and is not retried.
    /// </summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Upper bound for the whole operation: all attempts, body read, parsing and validation.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Retries after the first attempt for transient failures (5xx, 408, 429, network, attempt timeout).</summary>
    [Range(0, 3)]
    public int MaxRetries { get; set; } = 1;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Server-clock difference above which a diagnostic warning is logged. Never rejects or alters a timestamp.</summary>
    public TimeSpan SkewWarningThreshold { get; set; } = TimeSpan.FromMinutes(2);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!BaseUrl.IsAbsoluteUri || BaseUrl.Scheme != Uri.UriSchemeHttps)
        {
            yield return new ValidationResult("TimeProvider:BaseUrl must be an absolute HTTPS URL.", [nameof(BaseUrl)]);
        }

        if (AttemptTimeout <= TimeSpan.Zero || TotalTimeout <= TimeSpan.Zero || AttemptTimeout > TotalTimeout)
        {
            yield return new ValidationResult("Timeouts must be positive and AttemptTimeout must not exceed TotalTimeout.", [nameof(AttemptTimeout), nameof(TotalTimeout)]);
        }

        if (TotalTimeout > TimeSpan.FromSeconds(30))
        {
            yield return new ValidationResult("TotalTimeout must not exceed 30 seconds.", [nameof(TotalTimeout)]);
        }
    }
}
