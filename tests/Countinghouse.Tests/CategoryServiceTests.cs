using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class CategoryServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly CategoryService _categories;

    public CategoryServiceTests()
    {
        _categories = new CategoryService(_db);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Create_RejectsDuplicateNameUnderSameParent()
    {
        var (first, _) = await _categories.CreateAsync("Groceries", CategoryType.Expense, null);
        Assert.NotNull(first);

        var (duplicate, error) = await _categories.CreateAsync("Groceries", CategoryType.Expense, null);
        Assert.Null(duplicate);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Create_AllowsSameNameUnderDifferentParents()
    {
        var (auto, _) = await _categories.CreateAsync("Auto", CategoryType.Expense, null);
        var (home, _) = await _categories.CreateAsync("Home", CategoryType.Expense, null);

        var (a, errA) = await _categories.CreateAsync("Insurance", CategoryType.Expense, auto!.Id);
        var (b, errB) = await _categories.CreateAsync("Insurance", CategoryType.Expense, home!.Id);

        Assert.Null(errA);
        Assert.Null(errB);
        Assert.NotNull(a);
        Assert.NotNull(b);
    }

    [Fact]
    public async Task Delete_WithSubcategories_IsRefused()
    {
        var (parent, _) = await _categories.CreateAsync("Auto", CategoryType.Expense, null);
        await _categories.CreateAsync("Fuel", CategoryType.Expense, parent!.Id);

        var error = await _categories.DeleteAsync(parent.Id);
        Assert.NotNull(error);
        Assert.Equal(2, (await _categories.GetCategoriesAsync()).Count);
    }

    [Fact]
    public async Task Delete_LeavesTransactionsUncategorized()
    {
        var (category, _) = await _categories.CreateAsync("Groceries", CategoryType.Expense, null);

        int txnId;
        await using (var db = _db.CreateDbContext())
        {
            var account = new Account { Name = "Checking" };
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
            var txn = new Transaction
            {
                AccountId = account.Id,
                Amount = -50m,
                PostedDate = new DateOnly(2026, 1, 5),
                Payee = "Store",
                CategoryId = category!.Id,
                CategorySource = CategorySource.User,
            };
            db.Transactions.Add(txn);
            await db.SaveChangesAsync();
            txnId = txn.Id;
        }

        var error = await _categories.DeleteAsync(category!.Id);
        Assert.Null(error);

        await using var check = _db.CreateDbContext();
        var reloaded = await check.Transactions.FindAsync(txnId);
        Assert.Null(reloaded!.CategoryId);
        Assert.Equal(CategorySource.None, reloaded.CategorySource);
    }

    private async Task<Category> CategoryAsync(
        string name, CategoryType type = CategoryType.Expense, int? parentId = null) =>
        (await _categories.CreateAsync(name, type, parentId)).Category!;

    // One of everything that can point at a category.
    private async Task UseEverywhereAsync(int categoryId)
    {
        await using var db = _db.CreateDbContext();
        var account = new Account { Name = "Checking" };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();

        var guess = new Transaction { AccountId = account.Id, Amount = -5m, Payee = "Guessed" };
        guess.AssignGuess(categoryId, 0.9, 12);
        var chosen = new Transaction { AccountId = account.Id, Amount = -50m, Payee = "Chosen" };
        chosen.AssignCategory(categoryId, CategorySource.User);
        db.Transactions.AddRange(guess, chosen);
        db.CategoryRules.Add(new CategoryRule { Pattern = "Store", CategoryId = categoryId });
        db.ScheduledTransactions.Add(new ScheduledTransaction
        {
            AccountId = account.Id, Payee = "Bill", CategoryId = categoryId,
        });
        db.ScheduledSeries.Add(new ScheduledSeries
        {
            AccountId = account.Id, Payee = "Bill", CategoryId = categoryId,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Merge_MovesEverythingAndDeletesTheSource()
    {
        var source = await CategoryAsync("Gas & Fuel");
        var target = await CategoryAsync("Fuel");
        await UseEverywhereAsync(source.Id);

        Assert.Null(await _categories.MergeAsync(source.Id, target.Id));

        Assert.Equal("Fuel", Assert.Single(await _categories.GetCategoriesAsync()).Name);
        var usage = await _categories.GetUsageAsync();
        Assert.Equal(new CategoryUsage(2, 1, 2), usage[target.Id]);
        Assert.Single(usage);
    }

    [Fact]
    public async Task Merge_LeavesAGuessAGuess()
    {
        var source = await CategoryAsync("Gas & Fuel");
        var target = await CategoryAsync("Fuel");
        await UseEverywhereAsync(source.Id);

        await _categories.MergeAsync(source.Id, target.Id);

        await using var db = _db.CreateDbContext();
        var guess = db.Transactions.Single(t => t.Payee == "Guessed");
        Assert.Equal(CategorySource.History, guess.CategorySource);
        Assert.Equal(12, guess.CategoryEvidenceCount);
        Assert.Equal(CategorySource.User, db.Transactions.Single(t => t.Payee == "Chosen").CategorySource);
    }

    [Fact]
    public async Task Merge_IsRefusedWhenItWouldLoseSomething()
    {
        var parent = await CategoryAsync("Auto");
        await CategoryAsync("Fuel", parentId: parent.Id);
        var target = await CategoryAsync("Car");
        var adjustment = await CategoryAsync(AccountService.AdjustmentCategoryName, CategoryType.Transfer);

        Assert.NotNull(await _categories.MergeAsync(parent.Id, target.Id));
        Assert.NotNull(await _categories.MergeAsync(adjustment.Id, target.Id));
        Assert.NotNull(await _categories.MergeAsync(target.Id, target.Id));
        Assert.NotNull(await _categories.MergeAsync(target.Id, 9999));
        Assert.Equal(4, (await _categories.GetCategoriesAsync()).Count);
    }

    [Fact]
    public async Task Delete_WithRules_IsRefusedWithAReason()
    {
        var category = await CategoryAsync("Dining");
        await UseEverywhereAsync(category.Id);

        var error = await _categories.DeleteAsync(category.Id);

        Assert.Contains("rules", error);
        Assert.Single(await _categories.GetCategoriesAsync());
    }

    [Fact]
    public async Task Unused_SkipsAnythingWithAUseBelowItAndTheAdjustmentCategory()
    {
        var utilities = await CategoryAsync("Utilities");
        var water = await CategoryAsync("Water", parentId: utilities.Id);
        await CategoryAsync("Phone", parentId: utilities.Id);
        var rent = await CategoryAsync("Rent");
        await CategoryAsync("Storage", parentId: rent.Id);
        await CategoryAsync(AccountService.AdjustmentCategoryName, CategoryType.Transfer);
        await UseEverywhereAsync(water.Id);

        var unused = CategoryService.FindUnused(
            await _categories.GetCategoriesAsync(), await _categories.GetUsageAsync());

        Assert.Equal(["Phone", "Rent", "Storage"], unused.Select(c => c.Name).Order());
    }

    [Fact]
    public async Task RemoveUnused_KeepsAParentWhoseSubcategoryIsKept()
    {
        var rent = await CategoryAsync("Rent");
        var storage = await CategoryAsync("Storage", parentId: rent.Id);
        var office = await CategoryAsync("Office", parentId: rent.Id);

        Assert.Equal(1, await _categories.RemoveUnusedAsync([rent.Id, office.Id]));
        Assert.Equal(["Rent", "Storage"], (await _categories.GetCategoriesAsync()).Select(c => c.Name).Order());

        Assert.Equal(2, await _categories.RemoveUnusedAsync([rent.Id, storage.Id]));
        Assert.Empty(await _categories.GetCategoriesAsync());
    }

    [Fact]
    public async Task RemoveUnused_SkipsACategoryThatGainedAUse()
    {
        var category = await CategoryAsync("Dining");
        await UseEverywhereAsync(category.Id);

        Assert.Equal(0, await _categories.RemoveUnusedAsync([category.Id]));
        Assert.Single(await _categories.GetCategoriesAsync());
    }
}
