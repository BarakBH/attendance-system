using Attendance.Domain.Attendance;
using Attendance.Domain.Employees;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Attendance.Infrastructure.Persistence.Configurations;

internal sealed class WorkShiftConfiguration : IEntityTypeConfiguration<WorkShift>
{
    public const string OpenShiftIndexName = "UX_WorkShifts_Employee_Open";

    public void Configure(EntityTypeBuilder<WorkShift> builder)
    {
        builder.ToTable("WorkShifts", t =>
        {
            t.HasCheckConstraint(
                "CK_WorkShifts_ClockOutComplete",
                "([ClockOutUtc] IS NULL AND [ClockOutUtcOffsetSeconds] IS NULL AND [ClockOutSource] IS NULL AND [ClockOutProviderValue] IS NULL) OR " +
                "([ClockOutUtc] IS NOT NULL AND [ClockOutUtcOffsetSeconds] IS NOT NULL AND [ClockOutSource] IS NOT NULL AND [ClockOutProviderValue] IS NOT NULL)");
            t.HasCheckConstraint("CK_WorkShifts_ClockOutAfterClockIn", "[ClockOutUtc] IS NULL OR [ClockOutUtc] >= [ClockInUtc]");
            t.HasCheckConstraint("CK_WorkShifts_ClockInOffset", "[ClockInUtcOffsetSeconds] BETWEEN -64800 AND 64800");
            t.HasCheckConstraint("CK_WorkShifts_ClockOutOffset", "[ClockOutUtcOffsetSeconds] IS NULL OR [ClockOutUtcOffsetSeconds] BETWEEN -64800 AND 64800");
        });

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();

        // Target of the ledger's ownership foreign key: (company, employee, shift) must match exactly.
        builder.HasAlternateKey(s => new { s.CompanyId, s.EmployeeId, s.Id }).HasName("AK_WorkShifts_Company_Employee_Id");

        // Composite FK: a shift can only reference an employee of the same company.
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(s => new { s.CompanyId, s.EmployeeId })
            .HasPrincipalKey(e => new { e.CompanyId, e.Id })
            .HasConstraintName("FK_WorkShifts_Employees_CompanyId_EmployeeId")
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(s => s.TimeZoneId).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(s => s.ClockInSource).HasMaxLength(AttendanceTimestamp.MaxSourceLength).IsRequired();
        builder.Property(s => s.ClockInProviderValue).HasMaxLength(AttendanceTimestamp.MaxProviderValueLength).IsRequired();
        builder.Property(s => s.ClockOutSource).HasMaxLength(AttendanceTimestamp.MaxSourceLength);
        builder.Property(s => s.ClockOutProviderValue).HasMaxLength(AttendanceTimestamp.MaxProviderValueLength);
        builder.Property(s => s.RowVersion).IsRowVersion();

        builder.Ignore(s => s.IsOpen);
        builder.Ignore(s => s.Duration);

        // At most one open shift per employee, enforced by the database.
        builder.HasIndex(s => s.EmployeeId)
            .IsUnique()
            .HasFilter("[ClockOutUtc] IS NULL")
            .HasDatabaseName(OpenShiftIndexName);

        builder.HasIndex(s => new { s.EmployeeId, s.ClockInUtc, s.Id }).IsDescending(false, true, true).HasDatabaseName("IX_WorkShifts_Employee_ClockIn");
        builder.HasIndex(s => new { s.CompanyId, s.ClockInUtc, s.Id }).IsDescending(false, true, true).HasDatabaseName("IX_WorkShifts_Company_ClockIn");
    }
}
