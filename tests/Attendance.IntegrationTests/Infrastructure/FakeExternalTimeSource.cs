using System.Collections.Concurrent;
using System.Globalization;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>
/// Deterministic replacement for the external time provider. Test projects only (CLAUDE.md invariant 8).
/// By default every call returns a fresh, strictly increasing instant (one minute apart), shaped like a real
/// provider response. Tests can queue exact instants, inject failures, or hold calls at a gate to force races.
/// Tests in the "api" collection run sequentially, so per-test configuration is reset via <see cref="Reset"/>.
/// </summary>
public sealed class FakeExternalTimeSource : IExternalTimeSource
{
    private static readonly DateTime Origin = new(2026, 1, 5, 7, 0, 0, DateTimeKind.Utc);

    private readonly ConcurrentQueue<DateTime> _queued = new();
    private long _sequence;
    private int _calls;
    private volatile DomainError? _failure;
    private volatile Func<CancellationToken, Task>? _beforeReturn;

    public int Calls => Volatile.Read(ref _calls);

    public void Reset()
    {
        _queued.Clear();
        _failure = null;
        _beforeReturn = null;
        Interlocked.Exchange(ref _calls, 0);
    }

    /// <summary>The next calls return these instants, in order, instead of the default sequence.</summary>
    public void Enqueue(params DateTime[] utcInstants)
    {
        foreach (var instant in utcInstants)
        {
            _queued.Enqueue(instant);
        }
    }

    public void FailWith(DomainError error) => _failure = error;

    /// <summary>Runs after the timestamp is produced and before it is returned (used to hold callers at a barrier).</summary>
    public void BeforeReturn(Func<CancellationToken, Task> hook) => _beforeReturn = hook;

    public async Task<Result<AttendanceTimestamp>> GetCurrentTimeAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (_failure is { } failure)
        {
            return failure;
        }

        var instant = _queued.TryDequeue(out var queued)
            ? queued
            : Origin.AddMinutes(Interlocked.Increment(ref _sequence));

        if (_beforeReturn is { } hook)
        {
            await hook(cancellationToken);
        }

        return Create(instant);
    }

    /// <summary>Builds a timestamp exactly as the real provider client would after validation.</summary>
    public static AttendanceTimestamp Create(DateTime utcInstant)
    {
        var offset = ZurichTime.OffsetAt(utcInstant);
        var providerValue = new DateTimeOffset(utcInstant).ToOffset(offset).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);
        return new AttendanceTimestamp(utcInstant, (int)offset.TotalSeconds, "fake-provider", providerValue);
    }
}
