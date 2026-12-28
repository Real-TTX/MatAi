using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class FileRoom : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PicturePages",
                table: "ChatFile",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "Stored",
                table: "ChatFile",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            // The pictures beside older files are not counted; their text is (UTF-16).
            migrationBuilder.Sql("UPDATE \"ChatFile\" SET \"Stored\" = \"Size\" + 2 * COALESCE(\"TextLength\", 0);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PicturePages",
                table: "ChatFile");

            migrationBuilder.DropColumn(
                name: "Stored",
                table: "ChatFile");
        }
    }
}
