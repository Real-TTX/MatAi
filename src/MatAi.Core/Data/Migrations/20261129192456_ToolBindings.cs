using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class ToolBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BoundTo",
                table: "Credential",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManagedBy",
                table: "Credential",
                type: "TEXT",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BoundTo",
                table: "Credential");

            migrationBuilder.DropColumn(
                name: "ManagedBy",
                table: "Credential");
        }
    }
}
