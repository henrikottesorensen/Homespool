using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Homespool.Data.Migrations
{
    /// <inheritdoc />
    public partial class PrintJobEndedAtIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_PrintJobs_EndedAt",
                table: "PrintJobs",
                column: "EndedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PrintJobs_EndedAt",
                table: "PrintJobs");
        }
    }
}
