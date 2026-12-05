using Attendance.Domain.Attendance;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Attendance.Infrastructure.Persistence.Configurations;

internal sealed class AttendanceRequestConfiguration : IEntityTypeConfiguration<AttendanceRequest>
{
    public const string ShiftOperationIndexName = "UX_AttendanceRequests_Shift_Operation";

    public void Configure(EntityTypeBuilder<AttendanceRequest> builder)
    {
        builder.ToTable("AttendanceRequests", t => t.HasCheckConstraint("CK_AttendanceRequests_Operation", "[Operation] IN (1, 2)"));

        // The single request identity: one key per employee, scoped by the server-resolved company.
        builder.HasKey(r => new { r.CompanyId, r.EmployeeId, r.RequestKey }).HasName("PK_AttendanceRequests");

        builder.Property(r => r.Operation).HasConversion<byte>();

        // One ledger entry per attendance event: a shift has one Clock In and at most one Clock Out.
        // Its leading columns also serve as the child-side index of the ownership foreign key below.
        builder.HasIndex(r => new { r.CompanyId, r.EmployeeId, r.ShiftId, r.Operation })
            .IsUnique()
            .HasDatabaseName(ShiftOperationIndexName);

        // Composite ownership: the shift belongs to this employee and this company. The shift's own composite
        // foreign key to Employees(CompanyId, Id) then proves the employee belongs to the company.
        builder.HasOne<WorkShift>()
            .WithMany()
            .HasForeignKey(r => new { r.CompanyId, r.EmployeeId, r.ShiftId })
            .HasPrincipalKey(s => new { s.CompanyId, s.EmployeeId, s.Id })
            .HasConstraintName("FK_AttendanceRequests_WorkShifts_Owner")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
