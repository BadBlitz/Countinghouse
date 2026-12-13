using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class TransactionServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AccountService _accounts;
    private readonly TransactionService _transactions;

    public TransactionServiceTests()
    {
        _accounts = new AccountService(_db);
        _transactions = new TransactionService(_db);
    }

    public void Dispose() => _db.Dispose();

    private async Task<Account> CreateCheckingAsync(decimal opening = 100m)
    {
        return await _accounts.CreateAccountAsync(new Account
        {
            Name = "Checking",
            AccountType = AccountType.Checking,
            OpeningBalance = opening,
            OpeningBalanceDate = new DateOnly(2026, 1, 1),
        });
    }

    private static Transaction NewTxn(int accountId, decimal amount, DateOnly date, string payee = "Test") =>
        new()
        {
            AccountId = accountId,
            Amount = amount,
            PostedDate = date,
            Payee = payee,
            Source = TransactionSource.Manual,
        };

    [Fact]
    public async Task AddTransaction_UpdatesManualAccountBalance()
    {
        var account = await CreateCheckingAsync(100m);
        await _transactions.AddTransactionAsync(NewTxn(account.Id, -25.50m, new DateOnly(2026, 1, 5)));
        await _transactions.AddTransactionAsync(NewTxn(account.Id, 10m, new DateOnly(2026, 1, 6)));

        var reloaded = await _accounts.GetAccountAsync(account.Id);
        Assert.Equal(84.50m, reloaded!.CurrentBalance);
    }

    [Fact]
    public async Task Register_ComputesRunningBalanceInDateOrder()
    {
        var account = await CreateCheckingAsync(100m);
        // Inserted out of order on purpose; register must sort by date.
        await _transactions.AddTransactionAsync(NewTxn(account.Id, -30m, new DateOnly(2026, 1, 10)));
        await _transactions.AddTransactionAsync(NewTxn(account.Id, 50m, new DateOnly(2026, 1, 2)));

        var register = await _transactions.GetRegisterAsync(account.Id);

        Assert.Equal(2, register.Count);
        Assert.Equal(new DateOnly(2026, 1, 2), register[0].Transaction.PostedDate);
        Assert.Equal(150m, register[0].RunningBalance);
        Assert.Equal(120m, register[1].RunningBalance);
    }

    [Fact]
    public async Task DeleteTransaction_RecalculatesBalance()
    {
        var account = await CreateCheckingAsync(100m);
        var txn = await _transactions.AddTransactionAsync(NewTxn(account.Id, -40m, new DateOnly(2026, 1, 5)));

        await _transactions.DeleteTransactionAsync(txn.Id);

        var reloaded = await _accounts.GetAccountAsync(account.Id);
        Assert.Equal(100m, reloaded!.CurrentBalance);
        Assert.Empty(await _transactions.GetRegisterAsync(account.Id));
    }

    [Fact]
    public async Task EditingSyncedAmount_SetsIsUserModified()
    {
        var account = await CreateCheckingAsync();
        var txn = NewTxn(account.Id, -10m, new DateOnly(2026, 1, 5));
        txn.Source = TransactionSource.SimpleFin;
        txn.ExternalId = "sf-txn-1";
        await _transactions.AddTransactionAsync(txn);

        txn.Amount = -12m;
        await _transactions.UpdateTransactionAsync(txn);

        var register = await _transactions.GetRegisterAsync(account.Id);
        Assert.True(register.Single().Transaction.IsUserModified);
    }

    [Fact]
    public async Task EditingSyncedPayeeOnly_DoesNotSetIsUserModified()
    {
        var account = await CreateCheckingAsync();
        var txn = NewTxn(account.Id, -10m, new DateOnly(2026, 1, 5));
        txn.Source = TransactionSource.SimpleFin;
        txn.ExternalId = "sf-txn-1";
        await _transactions.AddTransactionAsync(txn);

        txn.Payee = "Renamed";
        await _transactions.UpdateTransactionAsync(txn);

        var register = await _transactions.GetRegisterAsync(account.Id);
        Assert.False(register.Single().Transaction.IsUserModified);
        Assert.Equal("Renamed", register.Single().Transaction.Payee);
    }

    [Fact]
    public async Task EditingManualAmount_DoesNotSetIsUserModified()
    {
        var account = await CreateCheckingAsync();
        var txn = await _transactions.AddTransactionAsync(NewTxn(account.Id, -10m, new DateOnly(2026, 1, 5)));

        txn.Amount = -20m;
        await _transactions.UpdateTransactionAsync(txn);

        var register = await _transactions.GetRegisterAsync(account.Id);
        Assert.False(register.Single().Transaction.IsUserModified);
        Assert.Equal(-20m, register.Single().Transaction.Amount);
    }
    // --- the uncategorized worklist ---

    private async Task<int> AddCategoryAsync(string name)
    {
        await using var db = _db.CreateDbContext();
        var category = new Category { Name = name, CategoryType = CategoryType.Expense };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        return category.Id;
    }

    [Fact]
    public async Task GetUncategorizedAsync_ReturnsOnlyRowsWithNoCategory_NewestFirst()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");

        await _transactions.AddTransactionAsync(NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1), "older"));
        await _transactions.AddTransactionAsync(NewTxn(account.Id, -6m, new DateOnly(2026, 8, 20), "newer"));
        var filed = await _transactions.AddTransactionAsync(NewTxn(account.Id, -7m, new DateOnly(2026, 8, 25), "filed"));
        await _transactions.SetCategoryAsync(filed.Id, groceries);

        var rows = await _transactions.GetUncategorizedAsync();

        Assert.Equal(2, rows.Count);
        Assert.Equal("newer", rows[0].Payee);
        Assert.Equal("older", rows[1].Payee);
    }

    [Fact]
    public async Task GetUncategorizedAsync_FiltersByAccount()
    {
        var checking = await CreateCheckingAsync();
        var other = await _accounts.CreateAccountAsync(new Account
        {
            Name = "Savings", AccountType = AccountType.Savings, OpeningBalance = 0m,
        });
        await _transactions.AddTransactionAsync(NewTxn(checking.Id, -5m, new DateOnly(2026, 8, 1)));
        await _transactions.AddTransactionAsync(NewTxn(other.Id, -5m, new DateOnly(2026, 8, 1)));

        var rows = await _transactions.GetUncategorizedAsync(checking.Id);

        Assert.Equal(checking.Id, Assert.Single(rows).AccountId);
    }

    [Fact]
    public async Task CountUncategorizedAsync_CountsEveryAccount()
    {
        var account = await CreateCheckingAsync();
        await _transactions.AddTransactionAsync(NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1)));
        await _transactions.AddTransactionAsync(NewTxn(account.Id, -6m, new DateOnly(2026, 8, 2)));

        Assert.Equal(2, await _transactions.CountUncategorizedAsync());
    }

    [Fact]
    public async Task SetCategoryAsync_AssignsAndClears()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var txn = await _transactions.AddTransactionAsync(NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1)));

        await _transactions.SetCategoryAsync(txn.Id, groceries);
        Assert.Equal(groceries, (await _transactions.GetRegisterAsync(account.Id))[0].Transaction.CategoryId);

        await _transactions.SetCategoryAsync(txn.Id, null);
        Assert.Null((await _transactions.GetRegisterAsync(account.Id))[0].Transaction.CategoryId);
    }

    // Categorizing a synced row must not set IsUserModified: that flag guards Amount/PostedDate
    // against re-sync, and setting it here would wrongly freeze those fields too.
    [Fact]
    public async Task SetCategoryAsync_DoesNotMarkASyncedRowUserModified()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");

        var txn = NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1));
        txn.Source = TransactionSource.SimpleFin;
        txn.ExternalId = "TXN-1";
        var saved = await _transactions.AddTransactionAsync(txn);

        await _transactions.SetCategoryAsync(saved.Id, groceries);

        await using var db = _db.CreateDbContext();
        Assert.False(db.Transactions.First(t => t.Id == saved.Id).IsUserModified);
    }

    [Fact]
    public async Task SetCategoryAsync_LeavesTheBalanceAlone()
    {
        var account = await CreateCheckingAsync(opening: 100m);
        var groceries = await AddCategoryAsync("Groceries");
        var txn = await _transactions.AddTransactionAsync(NewTxn(account.Id, -25m, new DateOnly(2026, 8, 1)));

        await _transactions.SetCategoryAsync(txn.Id, groceries);

        Assert.Equal(75m, (await _accounts.GetAccountAsync(account.Id))!.CurrentBalance);
    }

    // --- where a category came from ---

    private async Task<int> AddGuessAsync(int accountId, int categoryId, bool synced = true)
    {
        await using var db = _db.CreateDbContext();
        var txn = new Transaction
        {
            AccountId = accountId, Amount = -5m, PostedDate = new DateOnly(2026, 8, 1), Payee = "Grocerly",
            Source = synced ? TransactionSource.SimpleFin : TransactionSource.Manual,
            ExternalId = synced ? "TXN-GUESS" : null,
            CategoryId = categoryId, CategorySource = CategorySource.History,
            CategoryConfidence = 0.9, CategoryEvidenceCount = 10,
        };
        db.Transactions.Add(txn);
        await db.SaveChangesAsync();
        return txn.Id;
    }

    private async Task<Transaction> ReloadAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return db.Transactions.First(t => t.Id == id);
    }

    [Fact]
    public async Task SetCategoryAsync_RecordsTheUsersChoiceAndClearingRecordsNone()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var txn = await _transactions.AddTransactionAsync(NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1)));

        await _transactions.SetCategoryAsync(txn.Id, groceries);
        Assert.Equal(CategorySource.User, (await ReloadAsync(txn.Id)).CategorySource);

        await _transactions.SetCategoryAsync(txn.Id, null);
        Assert.Equal(CategorySource.None, (await ReloadAsync(txn.Id)).CategorySource);
    }

    // Confirming a guess is setting the category it already has. It becomes the user's, the guess
    // figures go, and — as for any category change — IsUserModified stays false.
    [Fact]
    public async Task ConfirmingAGuess_MakesItTheUsersAndLeavesIsUserModifiedFalse()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var id = await AddGuessAsync(account.Id, groceries);

        Assert.Equal(1, await _transactions.ConfirmGuessesAsync([id]));

        var row = await ReloadAsync(id);
        Assert.Equal(groceries, row.CategoryId);
        Assert.Equal(CategorySource.User, row.CategorySource);
        Assert.Null(row.CategoryConfidence);
        Assert.Null(row.CategoryEvidenceCount);
        Assert.False(row.IsUserModified);
    }

    [Fact]
    public async Task ConfirmingThroughSetCategory_LeavesIsUserModifiedFalse()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var id = await AddGuessAsync(account.Id, groceries);

        await _transactions.SetCategoryAsync(id, groceries);

        var row = await ReloadAsync(id);
        Assert.Equal(CategorySource.User, row.CategorySource);
        Assert.False(row.IsUserModified);
    }

    // A stale review page must not confirm a category the user has since replaced elsewhere.
    [Fact]
    public async Task ConfirmGuesses_SkipsRowsThatAreNoLongerGuesses()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var dining = await AddCategoryAsync("Dining");
        var id = await AddGuessAsync(account.Id, groceries);
        await _transactions.SetCategoryAsync(id, dining);

        Assert.Equal(0, await _transactions.ConfirmGuessesAsync([id]));
        Assert.Equal(dining, (await ReloadAsync(id)).CategoryId);
    }

    [Fact]
    public async Task GetHistoryGuesses_ListsOnlyGuesses()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var guess = await AddGuessAsync(account.Id, groceries, synced: false);
        var chosen = NewTxn(account.Id, -5m, new DateOnly(2026, 8, 2));
        chosen.CategoryId = groceries;
        await _transactions.AddTransactionAsync(chosen);

        var guesses = await _transactions.GetHistoryGuessesAsync();

        Assert.Equal(guess, Assert.Single(guesses).Id);
        Assert.Equal(1, await _transactions.CountHistoryGuessesAsync());
    }

    [Fact]
    public async Task AddTransaction_WithACategory_RecordsTheUsersChoice()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var txn = NewTxn(account.Id, -5m, new DateOnly(2026, 8, 1));
        txn.CategoryId = groceries;

        var saved = await _transactions.AddTransactionAsync(txn);

        Assert.Equal(CategorySource.User, (await ReloadAsync(saved.Id)).CategorySource);
    }

    [Fact]
    public async Task UpdateTransaction_ChangingTheCategoryMakesItTheUsers()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var dining = await AddCategoryAsync("Dining");
        var id = await AddGuessAsync(account.Id, groceries, synced: false);

        var edited = await ReloadAsync(id);
        edited.CategoryId = dining;
        await _transactions.UpdateTransactionAsync(edited);

        var row = await ReloadAsync(id);
        Assert.Equal(dining, row.CategoryId);
        Assert.Equal(CategorySource.User, row.CategorySource);
        Assert.Null(row.CategoryConfidence);
    }

    // Editing the memo of a guessed row is not a review of its category.
    [Fact]
    public async Task UpdateTransaction_LeavingTheCategoryAloneKeepsTheGuessMarked()
    {
        var account = await CreateCheckingAsync();
        var groceries = await AddCategoryAsync("Groceries");
        var id = await AddGuessAsync(account.Id, groceries, synced: false);

        var edited = await ReloadAsync(id);
        edited.Memo = "a note";
        await _transactions.UpdateTransactionAsync(edited);

        var row = await ReloadAsync(id);
        Assert.Equal(CategorySource.History, row.CategorySource);
        Assert.Equal(0.9, row.CategoryConfidence);
    }

    [Fact]
    public async Task SetCategoryAsync_ReportsARowThatNoLongerExists()
    {
        var groceries = await AddCategoryAsync("Groceries");

        Assert.False(await _transactions.SetCategoryAsync(12345, groceries));
    }

    // --- AssignCategory keeps the source honest ---

    [Fact]
    public void AssignCategory_RefusesAGuess()
    {
        var txn = new Transaction();
        Assert.Throws<ArgumentException>(() => txn.AssignCategory(1, CategorySource.History));
    }

    [Fact]
    public void AssignCategory_RefusesACategoryWithNoSource()
    {
        var txn = new Transaction();
        Assert.Throws<ArgumentException>(() => txn.AssignCategory(1, CategorySource.None));
    }

    [Fact]
    public void AssignCategory_ClearingAlwaysMeansNone()
    {
        var txn = new Transaction();
        txn.AssignGuess(1, 0.9, 10);

        txn.AssignCategory(null, CategorySource.User);

        Assert.Equal(CategorySource.None, txn.CategorySource);
        Assert.Null(txn.CategoryConfidence);
        Assert.Null(txn.CategoryEvidenceCount);
    }
}
