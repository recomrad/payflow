using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payflow.Api.src.Payflow.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class EventMembersPending2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Pending",
                table: "EventMembers",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Pending",
                table: "EventMembers");
        }
    }
}
