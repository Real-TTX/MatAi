using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReportMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MailError",
                table: "AutomationRun",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MailedTo",
                table: "AutomationRun",
                type: "TEXT",
                maxLength: 2600,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MailedUtc",
                table: "AutomationRun",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MailTo",
                table: "Automation",
                type: "TEXT",
                maxLength: 2600,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MailWhen",
                table: "Automation",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MailError",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "MailedTo",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "MailedUtc",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "MailTo",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "MailWhen",
                table: "Automation");
        }
    }
}
