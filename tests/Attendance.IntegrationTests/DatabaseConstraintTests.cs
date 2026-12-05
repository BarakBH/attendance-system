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

    // --- Audit references (D14): creator and deactivator must be employees of the same company ---

    [Fact]
    public async Task Creator_from_another_company_is_rejected_by_composite_foreign_key()
    {
        var (employee, adminOfOtherCompany) = await EmployeeAndForeignAdminAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            "UPDATE [Employees] SET [CreatedByEmployeeId] = @ref WHERE [Id] = @id", ("@ref", adminOfOtherCompany), ("@id", employee.Id)));

        AssertViolation(error, ConstraintViolation, "FK_Employees_CreatedBy_SameCompany");
    }

    [Fact]
    public async Task Non_existent_creator_is_rejected()
    {
        var employee = await Factory.CreateEmployeeAsync(await Factory.CreateCompanyAsync());

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            "UPDATE [Employees] SET [CreatedByEmployeeId] = @ref WHERE [Id] = @id", ("@ref", Guid.CreateVersion7()), ("@id", employee.Id)));

        AssertViolation(error, ConstraintViolation, "FK_Employees_CreatedBy_SameCompany");
    }

    [Fact]
    public async Task Deactivator_from_another_company_is_rejected_by_composite_foreign_key()
    {
        var (employee, adminOfOtherCompany) = await EmployeeAndForeignAdminAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            "UPDATE [Employees] SET [IsActive] = 0, [DeactivatedAtUtc] = SYSUTCDATETIME(), [DeactivatedByEmployeeId] = @ref WHERE [Id] = @id",
            ("@ref", adminOfOtherCompany), ("@id", employee.Id)));

        AssertViolation(error, ConstraintViolation, "FK_Employees_DeactivatedBy_SameCompany");
    }

    [Fact]
    public async Task Same_company_and_null_audit_references_are_accepted_and_a_referenced_creator_cannot_be_deleted()
    {
        var company = await Factory.CreateCompanyAsync();
        var admin = await Factory.CreateEmployeeAsync(company, Domain.Employees.EmployeeRole.CompanyAdmin); // CreatedBy NULL
        var employee = await Factory.CreateEmployeeAsync(company);
        await ExecuteAsync("UPDATE [Employees] SET [CreatedByEmployeeId] = @ref WHERE [Id] = @id", ("@ref", admin.Id), ("@id", employee.Id));

        Assert.Null((await EmployeeAsync(admin.Id)).CreatedByEmployeeId);
        Assert.Equal(admin.Id, (await EmployeeAsync(employee.Id)).CreatedByEmployeeId);
        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync("DELETE FROM [Employees] WHERE [Id] = @id", ("@id", admin.Id)));
        AssertViolation(error, ConstraintViolation, "FK_Employees_CreatedBy_SameCompany");
    }

    // --- Idempotency ledger (D1): one identity per key, composite ownership, one entry per event ---

    [Fact]
    public async Task Duplicate_request_identity_is_rejected_by_primary_key()
    {
        var (company, employee, shift) = await EmployeeWithShiftAsync();
        var key = Guid.NewGuid();
        await InsertLedgerAsync(company, employee, key, operation: 1, shift);
        var closed = await InsertAsync(company, employee, Utc(2026, 12, 3, 8, 0), Utc(2026, 12, 3, 9, 0));

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertLedgerAsync(company, employee, key, operation: 1, closed));

        AssertViolation(error, UniqueConstraintViolation, "PK_AttendanceRequests");
    }

    [Fact]
    public async Task Second_clock_in_entry_for_the_same_shift_is_rejected()
    {
        var (company, employee, shift) = await EmployeeWithShiftAsync();
        await InsertLedgerAsync(company, employee, Guid.NewGuid(), operation: 1, shift);

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertLedgerAsync(company, employee, Guid.NewGuid(), operation: 1, shift));

        AssertViolation(error, UniqueIndexViolation, "UX_AttendanceRequests_Shift_Operation");
    }

    [Fact]
    public async Task Ledger_entry_for_another_employees_shift_is_rejected_by_ownership_foreign_key()
    {
        var (company, _, shiftOfFirst) = await EmployeeWithShiftAsync();
        var second = await Factory.CreateEmployeeAsync(company);

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertLedgerAsync(company, second.Id, Guid.NewGuid(), operation: 1, shiftOfFirst));

        AssertViolation(error, ConstraintViolation, "FK_AttendanceRequests_WorkShifts_Owner");
    }

    [Fact]
    public async Task Ledger_entry_with_another_company_is_rejected_by_ownership_foreign_key()
    {
        var (_, employee, shift) = await EmployeeWithShiftAsync();
        var otherCompany = await Factory.CreateCompanyAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertLedgerAsync(otherCompany, employee, Guid.NewGuid(), operation: 1, shift));

        AssertViolation(error, ConstraintViolation, "FK_AttendanceRequests_WorkShifts_Owner");
    }

    [Fact]
    public async Task Unknown_operation_is_rejected_by_check_constraint()
    {
        var (company, employee, shift) = await EmployeeWithShiftAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => InsertLedgerAsync(company, employee, Guid.NewGuid(), operation: 3, shift));

        AssertViolation(error, ConstraintViolation, "CK_AttendanceRequests_Operation");
    }

    [Fact]
    public async Task Shift_referenced_by_the_ledger_cannot_be_deleted()
    {
        var (company, employee, shift) = await EmployeeWithShiftAsync();
        await InsertLedgerAsync(company, employee, Guid.NewGuid(), operation: 1, shift);

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync("DELETE FROM [WorkShifts] WHERE [Id] = @id", ("@id", shift)));

        AssertViolation(error, ConstraintViolation, "FK_AttendanceRequests_WorkShifts_Owner");
    }

    private const int UniqueConstraintViolation = 2627;

    private static void AssertViolation(SqlException error, int number, string constraint)
    {
        Assert.Equal(number, error.Number);
        Assert.Contains(constraint, error.Message, StringComparison.Ordinal);
    }

    private async Task<(TestEmployee Employee, Guid ForeignAdminId)> EmployeeAndForeignAdminAsync()
    {
        var employee = await Factory.CreateEmployeeAsync(await Factory.CreateCompanyAsync());
        var foreignAdmin = await Factory.CreateEmployeeAsync(await Factory.CreateCompanyAsync(), Domain.Employees.EmployeeRole.CompanyAdmin);
        return (employee, foreignAdmin.Id);
    }

    private async Task<(Guid CompanyId, Guid EmployeeId, Guid ShiftId)> EmployeeWithShiftAsync()
    {
        var company = await Factory.CreateCompanyAsync();
        var employee = await Factory.CreateEmployeeAsync(company);
        var shift = await InsertAsync(company, employee.Id, Utc(2026, 12, 1, 8, 0), clockOut: null);
        return (company, employee.Id, shift);
    }

    private Task InsertLedgerAsync(Guid companyId, Guid employeeId, Guid key, int operation, Guid shiftId) => ExecuteAsync(
        "INSERT INTO [AttendanceRequests] ([CompanyId], [EmployeeId], [RequestKey], [Operation], [ShiftId]) VALUES (@c, @e, @k, @o, @s)",
        ("@c", companyId), ("@e", employeeId), ("@k", key), ("@o", (byte)operation), ("@s", shiftId));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> InsertAsync(Guid companyId, Guid employeeId, DateTime clockIn, DateTime? clockOut)
    {
        var id = Guid.CreateVersion7();
        await using var connection = new SqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(InsertShift, connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@companyId", companyId);
        command.Parameters.AddWithValue("@employeeId", employeeId);
        command.Parameters.Add("@clockIn", System.Data.SqlDbType.DateTime2).Value = clockIn;
        command.Parameters.Add("@clockOut", System.Data.SqlDbType.DateTime2).Value = (object?)clockOut ?? DBNull.Value;
        await command.ExecuteNonQueryAsync();
        return id;
    }
}
