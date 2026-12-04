using Attendance.Application.Abstractions;
using Attendance.Domain.Companies;
using Attendance.Domain.Employees;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Attendance.Infrastructure.Persistence;

public sealed class SeedOptions
{
    public const string SectionName = "Seed";

    public bool Enabled { get; set; }

    /// <summary>Password assigned to all demo accounts. Development only; never configured in production.</summary>
    public string? DemoPassword { get; set; }
}

/// <summary>
/// Creates two fictitious demo companies to demonstrate tenant isolation. Runs only in the
/// Development environment when <c>Seed:Enabled=true</c>, and only on an empty database.
/// </summary>
internal sealed class DevelopmentDataSeeder(
    AttendanceDbContext db,
    IEmployeeProvisioner provisioner,
    TimeProvider auditClock,
    IOptions<SeedOptions> options,
    ILogger<DevelopmentDataSeeder> logger)
{
    private static readonly (string Company, (string Email, string First, string Last, EmployeeRole Role)[] People)[] DemoData =
    [
        ("Contoso Zurich AG",
        [
            ("admin@contoso.test", "Clara", "Keller", EmployeeRole.CompanyAdmin),
            ("anna.meier@contoso.test", "Anna", "Meier", EmployeeRole.Employee),
            ("luca.weber@contoso.test", "Luca", "Weber", EmployeeRole.Employee),
        ]),
        ("Fabrikam Basel AG",
        [
            ("admin@fabrikam.test", "Marco", "Huber", EmployeeRole.CompanyAdmin),
            ("sofia.brunner@fabrikam.test", "Sofia", "Brunner", EmployeeRole.Employee),
            ("noah.frei@fabrikam.test", "Noah", "Frei", EmployeeRole.Employee),
        ]),
    ];

    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        var password = options.Value.DemoPassword;
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("Seed:DemoPassword must be configured when seeding is enabled.");
        }

        if (await db.Companies.AnyAsync(cancellationToken))
        {
            logger.LogInformation("Demo seed skipped: database already contains companies");
            return;
        }

        foreach (var (companyName, people) in DemoData)
        {
            var company = Company.Create(companyName, auditClock.GetUtcNow().UtcDateTime);
            db.Companies.Add(company);
            await db.SaveChangesAsync(cancellationToken);

            foreach (var (email, first, last, role) in people)
            {
                var result = await provisioner.CreateAsync(company.Id, new NewEmployee(email, first, last, password), role, null, cancellationToken);
                if (!result.IsSuccess)
                {
                    throw new InvalidOperationException($"Demo seed failed for {email}: {result.Error.Code}");
                }
            }
        }

        logger.LogInformation("Demo seed created {CompanyCount} companies", DemoData.Length);
    }
}
