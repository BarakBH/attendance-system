using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Attendance.Infrastructure.Persistence;

/// <summary>
/// Preserves UTC semantics across SQL Server persistence: rejects non-UTC values on write
/// (no silent local-time conversion) and marks values read from <c>datetime2</c> as UTC.
/// </summary>
internal sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    v => EnsureUtc(v),
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
{
    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : throw new InvalidOperationException("Only UTC DateTime values (DateTimeKind.Utc) may be persisted.");
}
