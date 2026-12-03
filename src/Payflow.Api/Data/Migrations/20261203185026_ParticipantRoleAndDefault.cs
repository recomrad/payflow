using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payflow.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class ParticipantRoleAndDefault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultParticipantRole",
                table: "ExpenseEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Role",
                table: "EventParticipants",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultParticipantRole",
                table: "ExpenseEvents");

            migrationBuilder.DropColumn(
                name: "Role",
                table: "EventParticipants");
        }
    }
}
