using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class HistoryCategorizerTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 8, 27);
    private static readonly DateOnly Recent = new(2026, 3, 1);
    private static readonly DateOnly Old = new(2018, 3, 1);

    private readonly TestDb _db = new();
    private readonly HistoryCategorizer _categorizer;
    private int _accountId;

    public HistoryCategorizerTests() => _categorizer = new HistoryCategorizer(_db);

    public void Dispose() => _db.Dispose();

    private async Task<int> AccountAsync()
    {
        if (_accountId != 0)
            return _accountId;
        await using var db = _db.CreateDbContext();
        var account = new Account { Name = "Main Bank Checking", AccountType = AccountType.Checking };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return _accountId = account.Id;
    }

    private async Task<int> CategoryAsync(string name, CategoryType type = CategoryType.Expense)
    {
        await using var db = _db.CreateDbContext();
        var category = new Category { Name = name, CategoryType = type };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        return category.Id;
    }

    // Filed history: `count` rows for a payee under one category, by the given source.
    private async Task FiledAsync(
        string payee, int categoryId, int count,
        DateOnly? date = null, CategorySource source = CategorySource.User)
    {
        var accountId = await AccountAsync();
        await using var db = _db.CreateDbContext();
        for (var i = 0; i < count; i++)
        {
            db.Transactions.Add(new Transaction
            {
                AccountId = accountId, Payee = payee, Amount = -10m,
                PostedDate = (date ?? Recent).AddDays(i),
                CategoryId = categoryId, CategorySource = source,
                CategoryConfidence = source == CategorySource.History ? 0.9 : null,
                CategoryEvidenceCount = source == CategorySource.History ? 10 : null,
            });
        }
        await db.SaveChangesAsync();
    }

    private async Task<int> UncategorizedAsync(string payee, bool synced = false)
    {
        var accountId = await AccountAsync();
        await using var db = _db.CreateDbContext();
        var row = new Transaction
        {
            AccountId = accountId, Payee = payee, Amount = -12m, PostedDate = Today,
            Source = synced ? TransactionSource.SimpleFin : TransactionSource.Manual,
            ExternalId = synced ? Guid.NewGuid().ToString() : null,
        };
        db.Transactions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<Transaction> ReloadAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return await db.Transactions.AsNoTracking().FirstAsync(t => t.Id == id);
    }

    // --- the threshold ---

    [Fact]
    public async Task AtEightyPercent_Categorizes()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, 8);
        await FiledAsync("Grocerly", dining, 2);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.Categorized);
        var row = await ReloadAsync(target);
        Assert.Equal(groceries, row.CategoryId);
        Assert.Equal(CategorySource.History, row.CategorySource);
        Assert.Equal(0.8, row.CategoryConfidence!.Value, 6);
        Assert.Equal(10, row.CategoryEvidenceCount);
    }

    [Fact]
    public async Task BelowEightyPercent_IsATossupAndStaysUncategorized()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        // 79 of 100: just under the bar.
        await FiledAsync("Grocerly", groceries, 79, Old);
        await FiledAsync("Grocerly", dining, 21, Old);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(0, result.Categorized);
        Assert.Equal(1, result.Tossups);
        var row = await ReloadAsync(target);
        Assert.Null(row.CategoryId);
        Assert.Equal(CategorySource.None, row.CategorySource);
    }

    [Fact]
    public async Task TwoRowsOfEvidence_IsTooLittle()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 2);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(0, result.Categorized);
        Assert.Equal(1, result.TooLittleHistory);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    [Fact]
    public async Task ThreeRowsOfEvidence_IsEnough()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.Categorized);
        Assert.Equal(groceries, (await ReloadAsync(target)).CategoryId);
    }

    [Fact]
    public async Task APayeeWithNoHistory_IsTooLittle()
    {
        await UncategorizedAsync("Never Seen Before");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.Considered);
        Assert.Equal(1, result.TooLittleHistory);
    }

    // --- the recent window ---

    // Filing that has drifted: all of history says Groceries, the last three years say Medicine.
    [Fact]
    public async Task RecentFilingWinsWhenThereIsEnoughOfIt()
    {
        var groceries = await CategoryAsync("Groceries");
        var medicine = await CategoryAsync("Medicine");
        await FiledAsync("Cornerpharm", groceries, 40, Old);
        await FiledAsync("Cornerpharm", medicine, 6, Recent);
        var target = await UncategorizedAsync("Cornerpharm");

        await _categorizer.ApplyAllAsync(Today);

        var row = await ReloadAsync(target);
        Assert.Equal(medicine, row.CategoryId);
        Assert.Equal(6, row.CategoryEvidenceCount);
    }

    // Four recent rows is under MinRecentRows, so all of history decides, and all of history is
    // overwhelmingly Groceries.
    [Fact]
    public async Task ThinRecentWindowFallsBackToAllHistory()
    {
        var groceries = await CategoryAsync("Groceries");
        var medicine = await CategoryAsync("Medicine");
        await FiledAsync("Cornerpharm", groceries, 40, Old);
        await FiledAsync("Cornerpharm", medicine, CategoryEvidence.MinRecentRows - 1, Recent);
        var target = await UncategorizedAsync("Cornerpharm");

        await _categorizer.ApplyAllAsync(Today);

        var row = await ReloadAsync(target);
        Assert.Equal(groceries, row.CategoryId);
        Assert.Equal(44, row.CategoryEvidenceCount);
    }

    // --- what counts as evidence ---

    // Guesses voting for themselves: three earlier guesses must not be enough to make a fourth.
    [Fact]
    public async Task HistoryGuessesAreNotEvidence()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 5, source: CategorySource.History);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(0, result.Categorized);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    // And they can't tip a real split: 2 Groceries + 1 Dining by hand is 67%, whatever the guesses say.
    [Fact]
    public async Task HistoryGuessesDoNotTipTheShare()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, 2);
        await FiledAsync("Grocerly", dining, 1);
        await FiledAsync("Grocerly", groceries, 20, source: CategorySource.History);
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.Tossups);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    [Theory]
    [InlineData(CategorySource.User)]
    [InlineData(CategorySource.Import)]
    [InlineData(CategorySource.Rule)]
    public async Task ChosenCategoriesAreEvidence(CategorySource source)
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3, source: source);
        var target = await UncategorizedAsync("Grocerly");

        await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(groceries, (await ReloadAsync(target)).CategoryId);
    }

    // The history is in Quicken's spelling; the row is in the feed's.
    [Fact]
    public async Task EvidenceIsGroupedByNormalizedPayee()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 2);
        await FiledAsync("GROCERLY #0456 OTHERVILLE PA", groceries, 1);
        var target = await UncategorizedAsync("GROCERLY #0123 SOMETOWN OH", synced: true);

        await _categorizer.ApplyAllAsync(Today);

        var row = await ReloadAsync(target);
        Assert.Equal(groceries, row.CategoryId);
        Assert.Equal(3, row.CategoryEvidenceCount);
    }

    // --- what it may touch ---

    [Fact]
    public async Task NeverOverwritesACategoryAlreadySet()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, 10);
        await FiledAsync("Grocerly", dining, 1, Today);
        var diningRowId = (await ReloadLastAsync()).Id;

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(0, result.Considered);
        var row = await ReloadAsync(diningRowId);
        Assert.Equal(dining, row.CategoryId);
        Assert.Equal(CategorySource.User, row.CategorySource);
    }

    private async Task<Transaction> ReloadLastAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.Transactions.AsNoTracking().OrderByDescending(t => t.Id).FirstAsync();
    }

    // A rule outranks a guess. A row a rule covers that is still uncategorized is waiting for
    // the rules to run; the history pass leaves it for them.
    [Fact]
    public async Task RowsARuleCoversAreLeftForTheRule()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, 10);
        await using (var db = _db.CreateDbContext())
        {
            db.CategoryRules.Add(new CategoryRule
            {
                Pattern = "Grocerly", MatchType = CategoryRuleMatch.Contains, CategoryId = dining,
            });
            await db.SaveChangesAsync();
        }
        var target = await UncategorizedAsync("Grocerly");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.CoveredByRule);
        Assert.Equal(0, result.Categorized);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    [Fact]
    public async Task ADisabledRuleDoesNotHoldARowBack()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3);
        await using (var db = _db.CreateDbContext())
        {
            db.CategoryRules.Add(new CategoryRule
            {
                Pattern = "Grocerly", MatchType = CategoryRuleMatch.Exact, CategoryId = groceries,
                IsEnabled = false,
            });
            await db.SaveChangesAsync();
        }
        var target = await UncategorizedAsync("Grocerly");

        await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(groceries, (await ReloadAsync(target)).CategoryId);
    }

    [Fact]
    public async Task LeavesIsUserModifiedAndTheAmountAlone()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3);
        var target = await UncategorizedAsync("Grocerly", synced: true);

        await _categorizer.ApplyAllAsync(Today);

        var row = await ReloadAsync(target);
        Assert.False(row.IsUserModified);
        Assert.Equal(-12m, row.Amount);
    }

    [Fact]
    public async Task OnlyTheGivenRowsAreTouched()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3);
        var chosen = await UncategorizedAsync("Grocerly");
        var other = await UncategorizedAsync("Grocerly");

        await using var db = _db.CreateDbContext();
        var result = await HistoryCategorizer.ApplyAsync(db, [], [chosen], Today);

        Assert.Equal(1, result.Considered);
        Assert.Equal(groceries, (await ReloadAsync(chosen)).CategoryId);
        Assert.Null((await ReloadAsync(other)).CategoryId);
    }

    [Fact]
    public async Task AnEmptyIdListTouchesNothing()
    {
        var groceries = await CategoryAsync("Groceries");
        await FiledAsync("Grocerly", groceries, 3);
        var target = await UncategorizedAsync("Grocerly");

        await using var db = _db.CreateDbContext();
        var result = await HistoryCategorizer.ApplyAsync(db, [], [], Today);

        Assert.Equal(0, result.Considered);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    // "Transfer to ####" normalizes without its account number, so its evidence pools every
    // account's transfers. Transfers are left for transfer matching rather than guessed.
    [Fact]
    public async Task APayeeFiledAsATransferIsNotGuessed()
    {
        var savings = await CategoryAsync("Savings #1", CategoryType.Transfer);
        await FiledAsync("Transfer To 1111", savings, 10);
        var target = await UncategorizedAsync("Transfer To 2222");

        var result = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(1, result.Transfers);
        Assert.Equal(0, result.Categorized);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    // --- preview ---

    [Fact]
    public async Task PreviewCountsWithoutWriting()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, 5);
        await FiledAsync("Split Payee", groceries, 3);
        await FiledAsync("Split Payee", dining, 3);
        var target = await UncategorizedAsync("Grocerly");
        await UncategorizedAsync("Grocerly");
        await UncategorizedAsync("Split Payee");
        await UncategorizedAsync("Never Seen Before");

        var preview = await _categorizer.PreviewAsync(Today);

        Assert.Equal(4, preview.Considered);
        Assert.Equal(2, preview.Categorized);
        Assert.Equal(1, preview.Tossups);
        Assert.Equal(1, preview.TooLittleHistory);
        Assert.Equal(2, preview.Left);
        Assert.Null((await ReloadAsync(target)).CategoryId);
    }

    // --- the share, on totals that aren't round ---

    [Theory]
    [InlineData(4, 1, true)]   // 80.0%
    [InlineData(7, 2, false)]  // 77.8%
    [InlineData(9, 2, true)]   // 81.8%
    public async Task TheShareIsMeasuredExactly(int dominant, int other, bool guessed)
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        await FiledAsync("Grocerly", groceries, dominant, Old);
        await FiledAsync("Grocerly", dining, other, Old);
        var target = await UncategorizedAsync("Grocerly");

        await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(guessed ? groceries : (int?)null, (await ReloadAsync(target)).CategoryId);
    }

    // --- preview and apply agree ---

    // One of everything, so every count is exercised at once and they can be checked to add up.
    private async Task<(int Groceries, int Savings)> SeedOneOfEachVerdictAsync()
    {
        var groceries = await CategoryAsync("Groceries");
        var dining = await CategoryAsync("Dining");
        var savings = await CategoryAsync("Savings #1", CategoryType.Transfer);
        await FiledAsync("Grocerly", groceries, 5);
        await FiledAsync("Split Payee", groceries, 3);
        await FiledAsync("Split Payee", dining, 3);
        await FiledAsync("Transfer To 1111", savings, 4);
        await using (var db = _db.CreateDbContext())
        {
            db.CategoryRules.Add(new CategoryRule
            {
                Pattern = "Ruled Payee", MatchType = CategoryRuleMatch.Exact, CategoryId = dining,
            });
            await db.SaveChangesAsync();
        }
        await UncategorizedAsync("Grocerly");
        await UncategorizedAsync("GROCERLY #0123 SOMETOWN OH");
        await UncategorizedAsync("Split Payee");
        await UncategorizedAsync("Never Seen Before");
        await UncategorizedAsync("Transfer To 2222");
        await UncategorizedAsync("Ruled Payee");
        return (groceries, savings);
    }

    private static void AssertCountsAddUp(HistoryCategorization result) =>
        Assert.Equal(
            result.Considered,
            result.Categorized + result.Tossups + result.TooLittleHistory + result.CoveredByRule + result.Transfers);

    [Fact]
    public async Task PreviewAndApplyAgree_AndEveryRowLandsInOneCount()
    {
        await SeedOneOfEachVerdictAsync();

        var preview = await _categorizer.PreviewAsync(Today);
        var applied = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(6, preview.Considered);
        Assert.Equal(2, preview.Categorized);
        Assert.Equal(1, preview.Tossups);
        Assert.Equal(1, preview.TooLittleHistory);
        Assert.Equal(1, preview.Transfers);
        Assert.Equal(1, preview.CoveredByRule);
        AssertCountsAddUp(preview);
        AssertCountsAddUp(applied);
        Assert.Equal(
            (preview.Considered, preview.Categorized, preview.Tossups, preview.TooLittleHistory,
                preview.CoveredByRule, preview.Transfers),
            (applied.Considered, applied.Categorized, applied.Tossups, applied.TooLittleHistory,
                applied.CoveredByRule, applied.Transfers));
        Assert.Equal(preview.Guesses, applied.Guesses);
    }

    [Fact]
    public async Task ApplyWritesExactlyTheGuessesItReturns()
    {
        await SeedOneOfEachVerdictAsync();

        var applied = await _categorizer.ApplyAllAsync(Today);

        await using var db = _db.CreateDbContext();
        var written = await db.Transactions.AsNoTracking()
            .Where(t => t.CategorySource == CategorySource.History)
            .ToListAsync();
        Assert.Equal(applied.Guesses.Count, written.Count);
        foreach (var guess in applied.Guesses)
        {
            var row = written.Single(t => t.Id == guess.TransactionId);
            Assert.Equal(guess.CategoryId, row.CategoryId);
            Assert.Equal(guess.Confidence, row.CategoryConfidence);
            Assert.Equal(guess.EvidenceCount, row.CategoryEvidenceCount);
        }
    }

    // A second run finds nothing new to guess: the rows it filled are no longer blank, and its
    // own guesses don't count as evidence for the ones it left.
    [Fact]
    public async Task ApplyingTwiceGuessesNothingMoreTheSecondTime()
    {
        await SeedOneOfEachVerdictAsync();

        var first = await _categorizer.ApplyAllAsync(Today);
        var second = await _categorizer.ApplyAllAsync(Today);

        Assert.Equal(first.Considered - first.Categorized, second.Considered);
        Assert.Equal(0, second.Categorized);
    }
}
