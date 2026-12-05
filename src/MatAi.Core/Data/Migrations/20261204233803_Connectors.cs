using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatAi.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Connectors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Secret2Protected",
                table: "Credential",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Settings",
                table: "Credential",
                type: "TEXT",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ThreadKey",
                table: "Conversation",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EventId",
                table: "AutomationRun",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RepliedUtc",
                table: "AutomationRun",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplyError",
                table: "AutomationRun",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplyTo",
                table: "AutomationRun",
                type: "TEXT",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReplyToSender",
                table: "Automation",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceCheckedUtc",
                table: "Automation",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceCredentialId",
                table: "Automation",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceCursor",
                table: "Automation",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceError",
                table: "Automation",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceFolder",
                table: "Automation",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceFrom",
                table: "Automation",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceMatch",
                table: "Automation",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ThreadPerSender",
                table: "Automation",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ConnectorEvent",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AutomationId = table.Column<long>(type: "INTEGER", nullable: false),
                    CredentialId = table.Column<long>(type: "INTEGER", nullable: false),
                    Source = table.Column<int>(type: "INTEGER", nullable: false),
                    ExternalId = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Sender = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                    SenderName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Subject = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Text = table.Column<string>(type: "TEXT", maxLength: 16000, nullable: false),
                    Reference = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    ReceivedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    RunId = table.Column<long>(type: "INTEGER", nullable: true),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    NoReply = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreateDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreateUserId = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdateUserId = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdateState = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConnectorEvent", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Conversation_AutomationId_ThreadKey",
                table: "Conversation",
                columns: new[] { "AutomationId", "ThreadKey" });

            migrationBuilder.CreateIndex(
                name: "IX_Automation_SourceCredentialId",
                table: "Automation",
                column: "SourceCredentialId");

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorEvent_AutomationId_ExternalId",
                table: "ConnectorEvent",
                columns: new[] { "AutomationId", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorEvent_Status_AutomationId",
                table: "ConnectorEvent",
                columns: new[] { "Status", "AutomationId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConnectorEvent");

            migrationBuilder.DropIndex(
                name: "IX_Conversation_AutomationId_ThreadKey",
                table: "Conversation");

            migrationBuilder.DropIndex(
                name: "IX_Automation_SourceCredentialId",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "Secret2Protected",
                table: "Credential");

            migrationBuilder.DropColumn(
                name: "Settings",
                table: "Credential");

            migrationBuilder.DropColumn(
                name: "ThreadKey",
                table: "Conversation");

            migrationBuilder.DropColumn(
                name: "EventId",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "RepliedUtc",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "ReplyError",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "ReplyTo",
                table: "AutomationRun");

            migrationBuilder.DropColumn(
                name: "ReplyToSender",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceCheckedUtc",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceCredentialId",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceCursor",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceError",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceFolder",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceFrom",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "SourceMatch",
                table: "Automation");

            migrationBuilder.DropColumn(
                name: "ThreadPerSender",
                table: "Automation");
        }
    }
}
