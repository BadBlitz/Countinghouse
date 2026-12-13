using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Tests;

// The back-fill in AddTransactionCategorySource runs once, against a database full of rows that
// predate the column. TestDb's EnsureCreated never runs a migration, so this builds the schema
// through the real migrations up to the one before, writes rows the old way, and migrates on.
public class CategorySourceMigrationTests : IDisposable
{
    private const string PreviousMigration = "20261010125001_AddAccountLastSyncError";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly DbContextOptions<CountinghouseContext> _options;

    public CategorySourceMigrationTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<CountinghouseContext>().UseSqlite(_connection).Options;
    }

    public void Dispose() => _connection.Dispose();

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ExistingRowsGetASourceFromWhatTheyAre()
    {
        await using (var db = new CountinghouseContext(_options))
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);

        Execute("""
            INSERT INTO Accounts (Id, Name, AccountType, CurrentBalance, OpeningBalance, IsClosed, ExpectedMovement)
            VALUES (1, 'Main Bank Checking', 0, '0', '0', 0, 0);
            INSERT INTO Categories (Id, Name, CategoryType) VALUES (1, 'Groceries', 1);
            INSERT INTO Transactions
                (Id, AccountId, Amount, PostedDate, Payee, CategoryId, ClearedStatus, Pending, Source, IsUserModified, ImportBatchId)
            VALUES
                (1, 1, '-10', '2026-01-01', 'Imported, filed',      1,    2, 0, 0, 0, '0b6f4f8e-0000-0000-0000-000000000001'),
                (2, 1, '-10', '2026-01-02', 'Imported, unfiled',    NULL, 2, 0, 0, 0, '0b6f4f8e-0000-0000-0000-000000000001'),
                (3, 1, '-10', '2026-01-03', 'Entered, filed',       1,    0, 0, 0, 0, NULL),
                (4, 1, '-10', '2026-01-04', 'Synced, filed',        1,    1, 0, 1, 0, NULL),
                (5, 1, '-10', '2026-01-05', 'Synced, unfiled',      NULL, 1, 0, 1, 0, NULL);
            """);

        await using (var db = new CountinghouseContext(_options))
            await db.Database.MigrateAsync();

        await using var check = new CountinghouseContext(_options);
        var sources = await check.Transactions.AsNoTracking()
            .OrderBy(t => t.Id)
            .Select(t => t.CategorySource)
            .ToListAsync();

        Assert.Equal(
            [
                CategorySource.Import,
                CategorySource.None,
                CategorySource.User,
                // A synced row a rule filled in before the column existed can't be told from one
                // filed by hand; counting it as the user's is the accepted cost.
                CategorySource.User,
                CategorySource.None,
            ],
            sources);
        Assert.All(await check.Transactions.AsNoTracking().ToListAsync(), t =>
        {
            Assert.Null(t.CategoryConfidence);
            Assert.Null(t.CategoryEvidenceCount);
        });
    }

    // The configured model and the migrations must agree, or the column the code writes is not
    // the column the migration made.
    [Fact]
    public async Task MigratedSchemaMatchesTheModel()
    {
        await using var db = new CountinghouseContext(_options);
        await db.Database.MigrateAsync();

        Assert.False(db.Database.HasPendingModelChanges());
        var account = new Account { Name = "Main Bank Checking" };
        var category = new Category { Name = "Groceries" };
        db.AddRange(account, category);
        await db.SaveChangesAsync();
        db.Transactions.Add(new Transaction
        {
            AccountId = account.Id, Payee = "Grocerly", Amount = -1m, PostedDate = new DateOnly(2026, 1, 1),
            CategoryId = category.Id, CategorySource = CategorySource.History,
            CategoryConfidence = 0.85, CategoryEvidenceCount = 7,
        });
        await db.SaveChangesAsync();

        await using var check = new CountinghouseContext(_options);
        var row = await check.Transactions.AsNoTracking().SingleAsync();
        Assert.Equal(CategorySource.History, row.CategorySource);
        Assert.Equal(0.85, row.CategoryConfidence);
        Assert.Equal(7, row.CategoryEvidenceCount);
    }
}
