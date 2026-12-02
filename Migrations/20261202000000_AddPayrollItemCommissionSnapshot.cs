using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Sportive.API.Data;

#nullable disable

namespace Sportive.API.Migrations
{
    [DbContext(typeof(AppDbContext))]
    [Migration("20261202000000_AddPayrollItemCommissionSnapshot")]
    public partial class AddPayrollItemCommissionSnapshot : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CommissionSnapshotJson",
                table: "PayrollItems",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CommissionSnapshotJson",
                table: "PayrollItems");
        }
    }
}
