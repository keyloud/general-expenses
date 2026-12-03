using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeneralExpenses.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class TrackTelegramWriteAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "WriteAccess",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WriteAccessChangedAt",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WriteAccessObservedAt",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            // Существующие подтверждённые доставки уже доказывают, что чат был доступен.
            migrationBuilder.Sql("""
                UPDATE users u SET "WriteAccess" = 1
                WHERE u."Id" > 0 AND EXISTS (
                    SELECT 1 FROM receipt_deliveries d
                    WHERE d."ChatId" = u."Id" AND d."Pending" = 0 AND d."Failed" = 0
                )
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WriteAccess",
                table: "users");

            migrationBuilder.DropColumn(
                name: "WriteAccessChangedAt",
                table: "users");

            migrationBuilder.DropColumn(
                name: "WriteAccessObservedAt",
                table: "users");
        }
    }
}
