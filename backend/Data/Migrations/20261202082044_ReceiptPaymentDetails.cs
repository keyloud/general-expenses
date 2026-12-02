using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GeneralExpenses.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReceiptPaymentDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PaymentBank",
                table: "receipts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaymentPhone",
                table: "receipts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaymentUrl",
                table: "receipts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ParseMode",
                table: "receipt_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaymentUrl",
                table: "receipt_messages",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PaymentBank",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "PaymentPhone",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "PaymentUrl",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "ParseMode",
                table: "receipt_messages");

            migrationBuilder.DropColumn(
                name: "PaymentUrl",
                table: "receipt_messages");
        }
    }
}
