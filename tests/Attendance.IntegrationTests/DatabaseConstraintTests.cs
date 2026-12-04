using Attendance.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Attendance.IntegrationTests;

/// <summary>
/// Proves the database enforces the core invariants on its own, independent of application code,
/// by writing raw SQL that bypasses the domain model and the lock protocol.
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
public sealed class DatabaseConstraintTests(ApiFactory factory) : ApiTestBase(factory)
{
    private const string InsertShift = """
        INSERT INTO [WorkShifts] ([Id], [CompanyId], [EmployeeId], [TimeZoneId], [ClockInUtc], [ClockInUtcOffsetSeconds],
                                  [ClockInSource], [ClockInProviderValue], [ClockOutUtc], [ClockOutUtcOffsetSeconds],
                                  [ClockOutSource], [ClockOutProviderValue])
        VALUES (@id, @companyId, @employeeId, 'Europe/Zurich', @clockIn, 3600, 'raw-sql', 'raw',
                @clockOut, CASE WHEN @clockOut IS NULL THEN NULL ELSE 3600 END,
                CASE WHEN @clockOut IS NULL THEN NULL ELSE 'raw-sql' END, CASE WHEN @clockOut IS NULL THEN NULL ELSE 'raw' END)
        """;

    private const int UniqueIndexViolation = 2601;
    private const int ConstraintViolation = 547; // CHECK and FOREIGN KEY

    [Fact]
    public async Task Second_open_shift_for_the_same_employee_is_rejected_by_filtered_unique_index()
    {
        var company = await Factory.CreateCompanyAsync();
        var employee = await Factory.CreateEmployeeAsync(company);
        await InsertAsync(company, employee.Id, Utc(2026, 12, 1, 8, 0), clockOut: null);

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertAsync(company, employee.Id, Utc(2026, 12, 1, 9, 0), clockOut: null));

        Assert.Equal(UniqueIndexViolation, error.Number);
        Assert.Contains("UX_WorkShifts_Employee_Open", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closed_shifts_do_not_count_towards_the_open_shift_limit()
    {
        var company = await Factory.CreateCompanyAsync();
        var employee = await Factory.CreateEmployeeAsync(company);

        await InsertAsync(company, employee.Id, Utc(2026, 12, 1, 8, 0), Utc(2026, 12, 1, 12, 0));
        await InsertAsync(company, employee.Id, Utc(2026, 12, 1, 13, 0), Utc(2026, 12, 1, 17, 0));
        await InsertAsync(company, employee.Id, Utc(2026, 12, 2, 8, 0), clockOut: null);

        Assert.Equal(3, (await ShiftsOfAsync(employee.Id)).Count);
    }

    [Fact]
    public async Task Shift_whose_company_differs_from_the_employees_company_is_rejected_by_composite_foreign_key()
    {
        var companyA = await Factory.CreateCompanyAsync();
        var companyB = await Factory.CreateCompanyAsync();
        var employeeOfB = await Factory.CreateEmployeeAsync(companyB);

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertAsync(companyA, employeeOfB.Id, Utc(2026, 12, 1, 8, 0), clockOut: null));

        Assert.Equal(ConstraintViolation, error.Number);
        Assert.Contains("FOREIGN KEY", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clock_out_before_clock_in_is_rejected_by_check_constraint()
    {
        var company = await Factory.CreateCompanyAsync();
        var employee = await Factory.CreateEmployeeAsync(company);

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertAsync(company, employee.Id, Utc(2026, 12, 1, 12, 0), Utc(2026, 12, 1, 11, 59)));

        Assert.Equal(ConstraintViolation, error.Number);
        Assert.Contains("CK_WorkShifts_ClockOutAfterClockIn", error.Message, StringComparison.Ordinal);
    }

    private async Task InsertAsync(Guid companyId, Guid employeeId, DateTime clockIn, DateTime? clockOut)
    {
        await using var connection = new SqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(InsertShift, connection);
        command.Parameters.AddWithValue("@id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("@companyId", companyId);
        command.Parameters.AddWithValue("@employeeId", employeeId);
        command.Parameters.Add("@clockIn", System.Data.SqlDbType.DateTime2).Value = clockIn;
        command.Parameters.Add("@clockOut", System.Data.SqlDbType.DateTime2).Value = (object?)clockOut ?? DBNull.Value;
        await command.ExecuteNonQueryAsync();
    }
}
