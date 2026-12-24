using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Countinghouse.Domain.Data.Migrations
{
    /// <inheritdoc />
    public partial class LinkScheduledSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // On its own because SQLite has to rebuild the table to add a foreign key, which can't run
            // in a transaction. Alone, there is nothing half-applied for an interruption to leave.
            migrationBuilder.AddForeignKey(
                name: "FK_ScheduledTransactions_ScheduledSeries_SeriesId",
                table: "ScheduledTransactions",
                column: "SeriesId",
                principalTable: "ScheduledSeries",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ScheduledTransactions_ScheduledSeries_SeriesId",
                table: "ScheduledTransactions");
        }
    }
}
