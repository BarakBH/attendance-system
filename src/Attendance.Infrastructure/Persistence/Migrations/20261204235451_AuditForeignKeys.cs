using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Attendance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Employees_CompanyId_CreatedByEmployeeId",
                table: "Employees",
                columns: new[] { "CompanyId", "CreatedByEmployeeId" });

            migrationBuilder.CreateIndex(
                name: "IX_Employees_CompanyId_DeactivatedByEmployeeId",
                table: "Employees",
                columns: new[] { "CompanyId", "DeactivatedByEmployeeId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Employees_CreatedBy_SameCompany",
                table: "Employees",
                columns: new[] { "CompanyId", "CreatedByEmployeeId" },
                principalTable: "Employees",
                principalColumns: new[] { "CompanyId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Employees_DeactivatedBy_SameCompany",
                table: "Employees",
                columns: new[] { "CompanyId", "DeactivatedByEmployeeId" },
                principalTable: "Employees",
                principalColumns: new[] { "CompanyId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Employees_CreatedBy_SameCompany",
                table: "Employees");

            migrationBuilder.DropForeignKey(
                name: "FK_Employees_DeactivatedBy_SameCompany",
                table: "Employees");

            migrationBuilder.DropIndex(
                name: "IX_Employees_CompanyId_CreatedByEmployeeId",
                table: "Employees");

            migrationBuilder.DropIndex(
                name: "IX_Employees_CompanyId_DeactivatedByEmployeeId",
                table: "Employees");
        }
    }
}
