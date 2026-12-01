using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeneralExpenses.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class PreserveImportedPurchaseMeasures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_item_amount",
                table: "items");

            migrationBuilder.AddColumn<bool>(
                name: "IsImported",
                table: "items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "PurchaseQuantity",
                table: "items",
                type: "numeric(15,6)",
                precision: 15,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PurchaseUnit",
                table: "items",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PurchaseUnitAmount",
                table: "items",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_item_amount",
                table: "items",
                sql: "\"Amount\" BETWEEN 0 AND 100000000 AND (\"Amount\" > 0 OR \"IsImported\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_item_amount",
                table: "items");

            migrationBuilder.DropColumn(
                name: "IsImported",
                table: "items");

            migrationBuilder.DropColumn(
                name: "PurchaseQuantity",
                table: "items");

            migrationBuilder.DropColumn(
                name: "PurchaseUnit",
                table: "items");

            migrationBuilder.DropColumn(
                name: "PurchaseUnitAmount",
                table: "items");

            migrationBuilder.AddCheckConstraint(
                name: "ck_item_amount",
                table: "items",
                sql: "\"Amount\" BETWEEN 1 AND 100000000");
        }
    }
}
