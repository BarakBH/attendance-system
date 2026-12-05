using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Attendance.Infrastructure.Persistence;

/// <summary>
/// Used only by the EF Core CLI. It deliberately has <b>no connection string</b> (DECISIONS D10):
/// <c>migrations add</c>, <c>migrations script</c> and <c>migrations has-pending-model-changes</c> never connect and
/// work as usual, while any command that would touch a database (<c>database update</c>, <c>database drop</c>,
/// <c>migrations remove</c> without <c>--force</c>) fails unless the target is named explicitly with
/// <c>--connection</c>; <c>migrations list</c> lists the migrations without their applied status. This prevents the
/// CLI from silently connecting to whatever SQL Server happens to be running locally.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AttendanceDbContext>
{
    public AttendanceDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AttendanceDbContext>()
            .UseSqlServer()
            .AddInterceptors(new RequireExplicitConnection())
            .Options);

    /// <summary>Turns the provider's generic "connection string not initialized" error into an actionable one.</summary>
    private sealed class RequireExplicitConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            EnsureExplicit(connection);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            EnsureExplicit(connection);
            return ValueTask.FromResult(result);
        }

        private static void EnsureExplicit(DbConnection connection)
        {
            if (string.IsNullOrWhiteSpace(connection.ConnectionString))
            {
                throw new InvalidOperationException(
                    "The EF Core design-time context has no database connection by design. Pass the intended target " +
                    "explicitly, e.g. 'dotnet ef database update --connection \"<connection string>\"', or apply a " +
                    "reviewed script from 'dotnet ef migrations script --idempotent'. In Development the API applies " +
                    "migrations on startup. See README, \"Database migrations\".");
            }
        }
    }
}
