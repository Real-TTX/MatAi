using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class ChatPins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PinnedUtc",
                table: "Conversation",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PinnedUtc",
                table: "Conversation");
        }
    }
}
