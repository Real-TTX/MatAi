using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class EventAttachments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Attachments",
                table: "ConnectorEvent",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Attachments",
                table: "ConnectorEvent");
        }
    }
}
