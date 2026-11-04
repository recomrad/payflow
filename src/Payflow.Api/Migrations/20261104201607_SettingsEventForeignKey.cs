using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payflow.Api.Migrations
{
    /// <inheritdoc />
    public partial class SettingsEventForeignKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddForeignKey(
                name: "FK_Settings_ExpenseEvents_EventId",
                table: "Settings",
                column: "EventId",
                principalTable: "ExpenseEvents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Settings_ExpenseEvents_EventId",
                table: "Settings");
        }
    }
}
