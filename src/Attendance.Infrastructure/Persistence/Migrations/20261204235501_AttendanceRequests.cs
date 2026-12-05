using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Attendance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AttendanceRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkShifts_CompanyId_EmployeeId",
                table: "WorkShifts");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_WorkShifts_Company_Employee_Id",
                table: "WorkShifts",
                columns: new[] { "CompanyId", "EmployeeId", "Id" });

            migrationBuilder.CreateTable(
                name: "AttendanceRequests",
                columns: table => new
                {
                    CompanyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Operation = table.Column<byte>(type: "tinyint", nullable: false),
                    ShiftId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AttendanceRequests", x => new { x.CompanyId, x.EmployeeId, x.RequestKey });
                    table.CheckConstraint("CK_AttendanceRequests_Operation", "[Operation] IN (1, 2)");
                    table.ForeignKey(
                        name: "FK_AttendanceRequests_WorkShifts_Owner",
                        columns: x => new { x.CompanyId, x.EmployeeId, x.ShiftId },
                        principalTable: "WorkShifts",
                        principalColumns: new[] { "CompanyId", "EmployeeId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_AttendanceRequests_Shift_Operation",
                table: "AttendanceRequests",
                columns: new[] { "CompanyId", "EmployeeId", "ShiftId", "Operation" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AttendanceRequests");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_WorkShifts_Company_Employee_Id",
                table: "WorkShifts");

            migrationBuilder.CreateIndex(
                name: "IX_WorkShifts_CompanyId_EmployeeId",
                table: "WorkShifts",
                columns: new[] { "CompanyId", "EmployeeId" });
        }
    }
}
