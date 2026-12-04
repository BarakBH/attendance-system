using System.Net.Mail;
using Attendance.Application.Abstractions;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;

namespace Attendance.Application.Employees;

/// <summary>Employee administration for company administrators, always within the administrator's own company.</summary>
public sealed class EmployeeAdminService(IEmployeeDirectory directory, IEmployeeProvisioner provisioner)
{
    private const int MaxEmailLength = 256;
    private const int MaxPasswordLength = 128;

    public async Task<Result<EmployeeDto>> CreateAsync(CurrentEmployee admin, CreateEmployeeRequest request, CancellationToken cancellationToken)
    {
        var validation = Validate(request);
        if (validation is not null)
        {
            return validation;
        }

        // Role is fixed: administrators create regular employees only (D7). Company comes from the admin's membership.
        var created = await provisioner.CreateAsync(
            admin.CompanyId,
            new NewEmployee(request.Email!.Trim(), request.FirstName!.Trim(), request.LastName!.Trim(), request.InitialPassword!),
            EmployeeRole.Employee,
            admin.EmployeeId,
            cancellationToken);

        if (!created.IsSuccess)
        {
            return created.Error;
        }

        var dto = await directory.GetAsync(admin.CompanyId, created.Value, cancellationToken);
        return dto is null ? EmployeeErrors.NotFound : dto;
    }

    public Task<Result> DeactivateAsync(CurrentEmployee admin, Guid employeeId, CancellationToken cancellationToken) =>
        directory.DeactivateAsync(admin.CompanyId, employeeId, admin.EmployeeId, cancellationToken);

    private static DomainError? Validate(CreateEmployeeRequest request)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Trim().Length > Employee.MaxNameLength)
        {
            errors.Add($"firstName is required (max {Employee.MaxNameLength} characters).");
        }

        if (string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Trim().Length > Employee.MaxNameLength)
        {
            errors.Add($"lastName is required (max {Employee.MaxNameLength} characters).");
        }

        if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Trim().Length > MaxEmailLength || !IsEmail(request.Email.Trim()))
        {
            errors.Add("email must be a valid email address.");
        }

        if (string.IsNullOrEmpty(request.InitialPassword) || request.InitialPassword.Length > MaxPasswordLength)
        {
            errors.Add("initialPassword is required.");
        }

        return errors.Count == 0 ? null : new DomainError("request.invalid", string.Join(" ", errors), ErrorKind.Validation);
    }

    private static bool IsEmail(string value) =>
        MailAddress.TryCreate(value, out var address) && string.Equals(address.Address, value, StringComparison.OrdinalIgnoreCase);
}
