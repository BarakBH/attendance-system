using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Attendance.Infrastructure.Persistence;

/// <summary>
/// Used only by the EF Core CLI (e.g. <c>dotnet ef migrations add</c>), which does not connect to a database.
/// Contains no credentials; runtime connection strings come from user-secrets or environment variables.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AttendanceDbContext>
{
    public AttendanceDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AttendanceDbContext>()
            .UseSqlServer("Server=localhost;Database=Attendance_DesignTime;Integrated Security=true;TrustServerCertificate=True")
            .Options);
}
