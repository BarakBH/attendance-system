using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Infrastructure.Persistence;

/// <summary>Classifies SQL Server errors that represent expected business conflicts.</summary>
internal static class SqlServerErrors
{
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;
    private const int Deadlock = 1205;

    public static bool IsUniqueViolation(DbUpdateException exception, string? indexName = null) =>
        exception.InnerException is SqlException sql
        && sql.Number is UniqueIndexViolation or UniqueConstraintViolation
        && (indexName is null || sql.Message.Contains(indexName, StringComparison.OrdinalIgnoreCase));

    public static bool IsDeadlock(Exception exception) =>
        exception is SqlException { Number: Deadlock } || exception.InnerException is SqlException { Number: Deadlock };
}
