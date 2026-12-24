using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Countinghouse.Domain.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduledSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "SeriesDueDate",
                table: "ScheduledTransactions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ScheduledSeries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccountId = table.Column<int>(type: "INTEGER", nullable: false),
                    Amount = table.Column<decimal>(type: "TEXT", nullable: false),
                    Payee = table.Column<string>(type: "TEXT", nullable: false),
                    Memo = table.Column<string>(type: "TEXT", nullable: true),
                    CategoryId = table.Column<int>(type: "INTEGER", nullable: true),
                    BankDeducts = table.Column<bool>(type: "INTEGER", nullable: false),
                    RepeatEvery = table.Column<int>(type: "INTEGER", nullable: false),
                    RepeatUnit = table.Column<int>(type: "INTEGER", nullable: false),
                    StartDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    NextOccurrence = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduledSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ScheduledSeries_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ScheduledSeries_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduledTransactions_SeriesId_SeriesDueDate",
                table: "ScheduledTransactions",
                columns: new[] { "SeriesId", "SeriesDueDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduledSeries_AccountId",
                table: "ScheduledSeries",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_ScheduledSeries_CategoryId",
                table: "ScheduledSeries",
                column: "CategoryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ScheduledSeries");

            migrationBuilder.DropIndex(
                name: "IX_ScheduledTransactions_SeriesId_SeriesDueDate",
                table: "ScheduledTransactions");

            migrationBuilder.DropColumn(
                name: "SeriesDueDate",
                table: "ScheduledTransactions");
        }
    }
}
