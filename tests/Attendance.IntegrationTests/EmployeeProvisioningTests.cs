using Attendance.Application.Abstractions;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Persistence;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.IntegrationTests;

[Collection(ApiFixtureDefinition.Name)]
public sealed class EmployeeProvisioningTests(ApiFactory factory)
{
    [Fact]
    public async Task Creates_identity_user_and_employee_together()
    {
        var companyId = await factory.CreateCompanyAsync();
        var email = $"new-{Guid.NewGuid():N}@test.example";

        var result = await Provision(companyId, email);

        Assert.True(result.IsSuccess);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        var row = await (from e in db.Employees join u in db.Users on e.UserId equals u.Id where e.Id == result.Value select new { e.CompanyId, e.IsActive, u.Email }).SingleAsync();
        Assert.Equal(companyId, row.CompanyId);
        Assert.True(row.IsActive);
        Assert.Equal(email, row.Email);
    }

    [Fact]
    public async Task Rolls_back_identity_user_when_employee_insert_fails()
    {
        var email = $"orphan-{Guid.NewGuid():N}@test.example";
        var nonExistentCompany = Guid.CreateVersion7();

        await Assert.ThrowsAsync<DbUpdateException>(() => Provision(nonExistentCompany, email));
        var normalized = email.ToUpperInvariant();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        Assert.False(await db.Users.AnyAsync(u => u.NormalizedEmail == normalized));
    }

    [Fact]
    public async Task Rejects_duplicate_email_case_insensitively()
    {
        var companyId = await factory.CreateCompanyAsync();
        var email = $"dup-{Guid.NewGuid():N}@test.example";
        await Provision(companyId, email);

        var duplicate = await Provision(await factory.CreateCompanyAsync(), email.ToUpperInvariant());

        Assert.False(duplicate.IsSuccess);
        Assert.Equal(EmployeeErrors.EmailTaken, duplicate.Error);
    }

    [Fact]
    public async Task Concurrent_creation_with_same_email_succeeds_exactly_once()
    {
        var companyId = await factory.CreateCompanyAsync();
        var email = $"race-{Guid.NewGuid():N}@test.example";

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Provision(companyId, email))));

        var normalized = email.ToUpperInvariant();
        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal(EmployeeErrors.EmailTaken, r.Error));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
        Assert.Equal(1, await db.Users.CountAsync(u => u.NormalizedEmail == normalized));
    }

    private async Task<Domain.Common.Result<Guid>> Provision(Guid companyId, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<IEmployeeProvisioner>();
        return await provisioner.CreateAsync(companyId, new NewEmployee(email, "New", "Person", TestData.Password), EmployeeRole.Employee, null, CancellationToken.None);
    }
}
