using System.Diagnostics;
using System.Diagnostics.Metrics;
using Attendance.Application.Attendance;
using Attendance.Domain.Common;

namespace Attendance.Api;

/// <summary>
/// Outcome of every Clock In / Clock Out request (DECISIONS D15). Dimensions are bounded: the operation, the outcome
/// and, for failures, the stable error code (a fixed set of constants). Never IDs, keys, emails or messages.
/// </summary>
internal sealed class AttendanceMetrics
{
    public const string MeterName = "Attendance";
    public const string MutationsInstrument = "attendance.mutations";

    private readonly Counter<long> _mutations;

    public AttendanceMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _mutations = meter.CreateCounter<long>(
            MutationsInstrument,
            unit: "{request}",
            description: "Clock In and Clock Out requests by outcome: recorded, replayed, rejected, provider failure or cancelled.");
    }

    public void Succeeded(string operation, AttendanceMutationResult result) =>
        Add(operation, result.Replayed ? Outcome.Replayed : Outcome.Recorded, errorType: null);

    /// <summary>A definite failure: time-provider failures (503) are distinguished from business rejections.</summary>
    public void Failed(string operation, DomainError error) =>
        Add(operation, error.Kind == ErrorKind.Unavailable ? Outcome.ProviderFailure : Outcome.Rejected, error.Code);

    public void Cancelled(string operation) => Add(operation, Outcome.Cancelled, errorType: null);

    private void Add(string operation, string outcome, string? errorType)
    {
        var tags = new TagList { { "operation", operation }, { "outcome", outcome } };
        if (errorType is not null)
        {
            tags.Add("error.type", errorType);
        }

        _mutations.Add(1, tags);
    }

    public static class Operation
    {
        public const string ClockIn = "clock_in";
        public const string ClockOut = "clock_out";
    }

    /// <summary>The complete, bounded set of <c>outcome</c> values.</summary>
    public static class Outcome
    {
        public const string Recorded = "recorded";
        public const string Replayed = "replayed";
        public const string Rejected = "rejected";
        public const string ProviderFailure = "provider_failure";
        public const string Cancelled = "cancelled";
    }
}
