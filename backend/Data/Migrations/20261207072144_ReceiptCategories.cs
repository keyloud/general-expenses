using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeneralExpenses.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReceiptCategories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Category",
                table: "receipts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CategorySource",
                table: "receipts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "CreatedCategory",
                table: "receipts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phrase",
                table: "receipts",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecognizedCategory",
                table: "receipts",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_receipts_Category_CategorySource",
                table: "receipts",
                columns: new[] { "Category", "CategorySource" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_receipts_Category_CategorySource",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "CategorySource",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "CreatedCategory",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "Phrase",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "RecognizedCategory",
                table: "receipts");
        }
    }
}
