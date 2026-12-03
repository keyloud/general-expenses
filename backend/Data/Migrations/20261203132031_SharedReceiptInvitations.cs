using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeneralExpenses.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SharedReceiptInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SharedInviteToken",
                table: "receipts",
                type: "character varying(48)",
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "JoinedBySharedLink",
                table: "participants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_receipts_SharedInviteToken",
                table: "receipts",
                column: "SharedInviteToken",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_receipts_SharedInviteToken",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "SharedInviteToken",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "JoinedBySharedLink",
                table: "participants");
        }
    }
}
