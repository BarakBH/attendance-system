using Attendance.Domain.Companies;
using Attendance.Domain.Employees;
using Attendance.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Attendance.Infrastructure.Persistence.Configurations;

internal sealed class EmployeeConfiguration : IEntityTypeConfiguration<Employee>
{
    public void Configure(EntityTypeBuilder<Employee> builder)
    {
        builder.ToTable("Employees", t =>
        {
            t.HasCheckConstraint("CK_Employees_Role", "[Role] IN (1, 2)");
            t.HasCheckConstraint(
                "CK_Employees_ActiveState",
                "([IsActive] = 1 AND [DeactivatedAtUtc] IS NULL AND [DeactivatedByEmployeeId] IS NULL) OR ([IsActive] = 0 AND [DeactivatedAtUtc] IS NOT NULL)");
        });

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();

        // Target of the composite foreign key from WorkShifts: guarantees shift and employee share a company.
        builder.HasAlternateKey(e => new { e.CompanyId, e.Id }).HasName("AK_Employees_CompanyId_Id");

        builder.Property(e => e.UserId).HasMaxLength(450).IsRequired();
        builder.HasIndex(e => e.UserId).IsUnique();
        builder.HasOne<ApplicationUser>().WithOne().HasForeignKey<Employee>(e => e.UserId).OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).OnDelete(DeleteBehavior.Restrict);

        // Audit references must name an employee of the same company. Composite FKs onto (CompanyId, Id); a NULL
        // reference (seeded accounts) is not checked. NO ACTION: a referenced employee cannot be deleted.
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(e => new { e.CompanyId, e.CreatedByEmployeeId })
            .HasPrincipalKey(e => new { e.CompanyId, e.Id })
            .HasConstraintName("FK_Employees_CreatedBy_SameCompany")
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(e => new { e.CompanyId, e.DeactivatedByEmployeeId })
            .HasPrincipalKey(e => new { e.CompanyId, e.Id })
            .HasConstraintName("FK_Employees_DeactivatedBy_SameCompany")
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(e => e.FirstName).HasMaxLength(Employee.MaxNameLength).IsRequired();
        builder.Property(e => e.LastName).HasMaxLength(Employee.MaxNameLength).IsRequired();
        builder.Property(e => e.Role).HasConversion<byte>();
        builder.Property(e => e.RowVersion).IsRowVersion();

        builder.HasIndex(e => new { e.CompanyId, e.LastName, e.FirstName });
    }
}
