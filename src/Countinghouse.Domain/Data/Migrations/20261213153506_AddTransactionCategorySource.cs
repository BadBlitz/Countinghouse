using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Countinghouse.Domain.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTransactionCategorySource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CategoryConfidence",
                table: "Transactions",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CategoryEvidenceCount",
                table: "Transactions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CategorySource",
                table: "Transactions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            // Existing rows: imported rows with a category were filed in Quicken; any other row
            // with a category is treated as the user's choice. Rows a rule filled in before this
            // column existed can't be told apart from hand-filed ones, and counting them as the
            // user's is the accepted cost. Values are CategorySource: 1 = User, 2 = Import.
            migrationBuilder.Sql(
                "UPDATE Transactions SET CategorySource = 2 " +
                "WHERE CategoryId IS NOT NULL AND ImportBatchId IS NOT NULL;");
            migrationBuilder.Sql(
                "UPDATE Transactions SET CategorySource = 1 " +
                "WHERE CategoryId IS NOT NULL AND ImportBatchId IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CategoryConfidence",
                table: "Transactions");

            migrationBuilder.DropColumn(
                name: "CategoryEvidenceCount",
                table: "Transactions");

            migrationBuilder.DropColumn(
                name: "CategorySource",
                table: "Transactions");
        }
    }
}
