namespace Attendance.Api.Endpoints;

/// <summary>
/// The <c>Idempotency-Key</c> request header required on Clock In / Clock Out (DECISIONS D1). One logical user action
/// carries one client-generated UUID; resending the same key never records a second attendance event.
/// </summary>
internal static class IdempotencyKeyHeader
{
    public const string Name = "Idempotency-Key";

    /// <summary>Set on responses that replay an already committed request (nothing was written).</summary>
    public const string ReplayedHeaderName = "Idempotent-Replayed";

    /// <summary>Accepts exactly one header value holding a non-empty UUID in the canonical 8-4-4-4-12 form.</summary>
    public static bool TryRead(HttpRequest request, out Guid key)
    {
        key = Guid.Empty;
        var values = request.Headers[Name];
        return values.Count == 1
            && Guid.TryParseExact(values[0], "D", out key)
            && key != Guid.Empty;
    }
}
