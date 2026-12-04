using Attendance.Application.Abstractions;
using Attendance.Domain.Companies;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.IntegrationTests.Infrastructure;

public sealed record TestEmployee(Guid Id, Guid CompanyId, string Email, string Password);

/// <summary>Creates isolated tenants per test (unique names and emails), so tests need no database reset.</summary>
public static class TestData
{
    public const string Password = "Test-Passw0rd";

    public static async Task<Guid> CreateCompanyAsync(this ApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        var company = Company.Create($"Company {Guid.NewGuid():N}", DateTime.UtcNow);
        db.Companies.Add(company);
        await db.SaveChangesAsync();
        return company.Id;
    }

    public static async Task<TestEmployee> CreateEmployeeAsync(this ApiFactory factory, Guid companyId, EmployeeRole role = EmployeeRole.Employee)
    {
        var email = $"user-{Guid.NewGuid():N}@test.example";
        await using var scope = factory.Services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<IEmployeeProvisioner>();
        var result = await provisioner.CreateAsync(companyId, new NewEmployee(email, "Test", "User", Password), role, null, CancellationToken.None);
        return new TestEmployee(result.Value, companyId, email, Password);
    }

    /// <summary>Deactivates directly in the database (simulates an administrator action from another session).</summary>
    public static async Task DeactivateInDatabaseAsync(this ApiFactory factory, Guid employeeId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        await db.Employees.Where(e => e.Id == employeeId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsActive, false).SetProperty(e => e.DeactivatedAtUtc, DateTime.UtcNow));
    }
}
