using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class ScheduledTransactionServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ScheduledTransactionService _service;

    private static readonly DateOnly Today = new(2026, 8, 10);

    // The bank's reading, and entries logged before and after it.
    private static readonly DateTime AsOf = new(2026, 8, 10, 9, 0, 0);
    private static readonly DateTime BeforeReading = AsOf.AddDays(-1);
    private static readonly DateTime AfterReading = AsOf.AddHours(1);

    public ScheduledTransactionServiceTests() => _service = new ScheduledTransactionService(_db);

    public void Dispose() => _db.Dispose();

    private async Task<int> SeedAccountAsync(
        decimal balance, bool synced = true, AccountType type = AccountType.Checking, decimal? minimum = null)
    {
        await using var db = _db.CreateDbContext();
        var account = new Account
        {
            Name = "Checking",
            AccountType = type,
            CurrentBalance = balance,
            BalanceAsOf = AsOf,
            MinimumBalance = minimum,
            SimpleFinConnection = synced
                ? new SimpleFinConnection { InstitutionLabel = "Main Bank", EncryptedAccessUrl = "x" }
                : null,
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    private async Task<int> SeedEntryAsync(
        int accountId, decimal amount, DateOnly date, bool bankDeducts = false, DateTime? createdAt = null,
        int? categoryId = null, string? memo = null)
    {
        await using var db = _db.CreateDbContext();
        var entry = new ScheduledTransaction
        {
            AccountId = accountId, Amount = amount, ExpectedDate = date, Payee = "Electric bill",
            BankDeducts = bankDeducts, CreatedAt = createdAt ?? BeforeReading,
            CategoryId = categoryId, Memo = memo,
        };
        db.ScheduledTransactions.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    private async Task<int> SeedRowAsync(
        int accountId, decimal amount, DateOnly date, bool pending = false,
        int? categoryId = null, CategorySource source = CategorySource.None)
    {
        await using var db = _db.CreateDbContext();
        var row = new Transaction
        {
            AccountId = accountId, Amount = amount, PostedDate = date, Payee = "FEED PAYEE", Memo = "feed memo",
            Pending = pending, Source = TransactionSource.SimpleFin, ExternalId = Guid.NewGuid().ToString(),
        };
        row.AssignCategory(categoryId, source);
        db.Transactions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<int> SeedCategoryAsync(string name)
    {
        await using var db = _db.CreateDbContext();
        var category = new Category { Name = name, CategoryType = CategoryType.Expense };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        return category.Id;
    }

    private Transaction Row(int id)
    {
        using var db = _db.CreateDbContext();
        return db.Transactions.Single(t => t.Id == id);
    }

    [Fact]
    public async Task NoForecastWithoutOpenEntries()
    {
        var account = await SeedAccountAsync(500m);

        Assert.Null(await _service.GetForecastAsync(account, Today));
        Assert.Empty(await _service.GetForecastsAsync(Today));
    }

    [Fact]
    public async Task ProjectionCountsPendingRowsAndEveryOpenEntryHoweverFarOut()
    {
        var account = await SeedAccountAsync(1000m);
        await SeedRowAsync(account, -100m, Today, pending: true);
        await SeedRowAsync(account, -50m, Today);
        await SeedEntryAsync(account, 700m, Today.AddDays(200));
        await SeedEntryAsync(account, -600m, Today.AddDays(5));

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(900m, forecast!.StartingBalance);
        Assert.Equal([300m, 1000m], forecast.Rows.Select(r => r.ProjectedBalance));
        Assert.Equal(1000m, forecast.ProjectedBalance);
        Assert.Equal(300m, forecast.LowestBalance);
        Assert.Equal(Today.AddDays(5), forecast.LowestDate);
        Assert.False(forecast.BelowMinimum);
    }

    [Fact]
    public async Task EntryTheBankAlreadyDeductedIsNotSubtractedAgain()
    {
        var account = await SeedAccountAsync(1000m);
        await SeedEntryAsync(account, -200m, Today.AddDays(3), bankDeducts: true);

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(1000m, forecast!.ProjectedBalance);
        Assert.True(forecast.Rows[0].AlreadyDeducted);
    }

    // Until the bank publishes a balance newer than the entry, that balance can't include it.
    [Fact]
    public async Task BankDeductedEntryStillCountsUntilTheNextReading()
    {
        var account = await SeedAccountAsync(1000m);
        await SeedEntryAsync(account, -200m, Today.AddDays(3), bankDeducts: true, createdAt: AfterReading);

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(800m, forecast!.ProjectedBalance);
    }

    [Fact]
    public async Task PendingRowMatchedToABankDeductedEntryIsNotSubtractedAgain()
    {
        var account = await SeedAccountAsync(1000m);
        var entry = await SeedEntryAsync(account, -200m, Today, bankDeducts: true);
        var row = await SeedRowAsync(account, -200m, Today, pending: true);
        await SeedEntryAsync(account, -10m, Today.AddDays(1));
        Assert.Null(await _service.MatchAsync(entry, row));

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(990m, forecast!.ProjectedBalance);
    }

    [Fact]
    public async Task ManualAccountIgnoresTheBankDeductsFlag()
    {
        var account = await SeedAccountAsync(1000m, synced: false);
        await SeedEntryAsync(account, -200m, Today.AddDays(3), bankDeducts: true);

        Assert.Equal(800m, (await _service.GetForecastAsync(account, Today))!.ProjectedBalance);
    }

    [Theory]
    [InlineData(AccountType.Checking, null, true)]   // falls to -100: below the default floor of zero
    [InlineData(AccountType.CreditCard, null, false)]
    [InlineData(AccountType.CreditCard, 0, true)]
    [InlineData(AccountType.Checking, -500, false)]
    public async Task WarnsBelowTheMinimum(AccountType type, int? minimum, bool expected)
    {
        var account = await SeedAccountAsync(100m, type: type, minimum: minimum);
        await SeedEntryAsync(account, -200m, Today.AddDays(3));

        Assert.Equal(expected, (await _service.GetForecastAsync(account, Today))!.BelowMinimum);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public async Task LateEntryIsFlaggedAfterAWeekAndStillCounted(int daysLate, bool overdue)
    {
        var account = await SeedAccountAsync(1000m);
        await SeedEntryAsync(account, -200m, Today.AddDays(-daysLate));

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(overdue, forecast!.Rows[0].Overdue);
        Assert.Equal(800m, forecast.LowestBalance);
        Assert.Equal(Today, forecast.LowestDate);
    }

    [Theory]
    [InlineData(-200, 7, true)]
    [InlineData(-200, 8, false)]
    [InlineData(-200, -3, true)]
    [InlineData(-200, -4, false)]
    [InlineData(-201, 0, false)]
    public async Task PossibleMatchNeedsTheSameAmountWithinAFewDays(int amount, int daysOff, bool offered)
    {
        var account = await SeedAccountAsync(1000m);
        await SeedEntryAsync(account, -200m, Today);
        await SeedRowAsync(account, amount, Today.AddDays(daysOff));

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(offered ? 1 : 0, forecast!.Rows[0].PossibleMatches.Count);
    }

    [Fact]
    public async Task MatchByHandCarriesTheEntryOntoTheRowAndUnmatchPutsTheFeedBack()
    {
        var utilities = await SeedCategoryAsync("Utilities");
        var guessed = await SeedCategoryAsync("Guessed");
        var account = await SeedAccountAsync(1000m);
        var entry = await SeedEntryAsync(account, -200m, Today, categoryId: utilities, memo: "August");
        var row = await SeedRowAsync(account, -212m, Today.AddDays(2), categoryId: guessed, source: CategorySource.Rule);

        Assert.Null(await _service.MatchAsync(entry, row));

        var matched = Row(row);
        Assert.Equal("Electric bill", matched.Payee);
        Assert.Equal("August", matched.Memo);
        Assert.Equal(utilities, matched.CategoryId);
        Assert.Equal(CategorySource.User, matched.CategorySource);
        Assert.Equal(-212m, matched.Amount);
        Assert.False(matched.IsUserModified);
        Assert.Null(await _service.GetForecastAsync(account, Today));
        Assert.Contains(row, await _service.GetMatchedTransactionIdsAsync(account));

        await _service.UnmatchAsync(row);

        var restored = Row(row);
        Assert.Equal("FEED PAYEE", restored.Payee);
        Assert.Equal("feed memo", restored.Memo);
        Assert.Null(restored.CategoryId);
        Assert.Equal(CategorySource.None, restored.CategorySource);
        Assert.Single((await _service.GetForecastAsync(account, Today))!.Rows);
    }

    [Fact]
    public async Task BlankFieldsAndACategoryTheUserChoseAreKept()
    {
        var utilities = await SeedCategoryAsync("Utilities");
        var chosen = await SeedCategoryAsync("Chosen");
        var account = await SeedAccountAsync(1000m);
        var entry = await SeedEntryAsync(account, -200m, Today, categoryId: utilities);
        var row = await SeedRowAsync(account, -200m, Today, categoryId: chosen, source: CategorySource.User);

        await _service.MatchAsync(entry, row);
        Assert.Equal("feed memo", Row(row).Memo);
        Assert.Equal(chosen, Row(row).CategoryId);

        await _service.UnmatchAsync(row);
        Assert.Equal(chosen, Row(row).CategoryId);
    }

    [Fact]
    public async Task OneTransactionCannotSettleTwoEntries()
    {
        var account = await SeedAccountAsync(1000m);
        var first = await SeedEntryAsync(account, -200m, Today);
        var second = await SeedEntryAsync(account, -200m, Today);
        var row = await SeedRowAsync(account, -200m, Today);

        Assert.Null(await _service.MatchAsync(first, row));

        Assert.NotNull(await _service.MatchAsync(second, row));
        Assert.Empty((await _service.GetForecastAsync(account, Today))!.Rows.Single().PossibleMatches);
        Assert.Empty(await _service.GetMatchCandidatesAsync(second));
    }

    [Fact]
    public async Task DeletingTheMatchedTransactionReopensTheEntry()
    {
        var account = await SeedAccountAsync(1000m);
        var entry = await SeedEntryAsync(account, -200m, Today);
        var row = await SeedRowAsync(account, -200m, Today);
        await _service.MatchAsync(entry, row);

        await new TransactionService(_db).DeleteTransactionAsync(row);

        Assert.Equal(entry, (await _service.GetForecastAsync(account, Today))!.Rows.Single().Entry.Id);
    }

    [Fact]
    public async Task DismissedEntryLeavesTheForecastAndCannotBeMatched()
    {
        var account = await SeedAccountAsync(1000m);
        var entry = await SeedEntryAsync(account, -200m, Today);
        var row = await SeedRowAsync(account, -200m, Today);

        await _service.DismissAsync(entry);

        Assert.Null(await _service.GetForecastAsync(account, Today));
        Assert.NotNull(await _service.MatchAsync(entry, row));
    }

    [Fact]
    public async Task AddValidatesAndOnlyLetsMoneyOutBeBankDeducted()
    {
        var account = await SeedAccountAsync(1000m);
        ScheduledTransaction Entry(decimal amount, string payee = "Payroll") => new()
        {
            AccountId = account, Amount = amount, Payee = payee, ExpectedDate = Today, BankDeducts = true,
        };

        Assert.NotNull(await _service.AddAsync(Entry(0m)));
        Assert.NotNull(await _service.AddAsync(Entry(-5m, " ")));
        Assert.Null(await _service.AddAsync(Entry(300m)));

        Assert.False((await _service.GetForecastAsync(account, Today))!.Rows.Single().Entry.BankDeducts);
    }

    private async Task<int> SeedHandEntryAsync(
        int accountId, DateOnly date, ClearedStatus status = ClearedStatus.Uncleared, Guid? batch = null)
    {
        await using var db = _db.CreateDbContext();
        var row = new Transaction
        {
            AccountId = accountId, Amount = -200m, PostedDate = date, Payee = "Card payment", Memo = "January",
            CheckNumber = "101", Source = TransactionSource.Manual, ClearedStatus = status, ImportBatchId = batch,
        };
        db.Transactions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    [Fact]
    public async Task FutureHandEntriesBecomeScheduledEntries()
    {
        var category = await SeedCategoryAsync("Utilities");
        var account = await SeedAccountAsync(1000m);
        var future = await SeedHandEntryAsync(account, Today.AddDays(5));
        await new TransactionService(_db).SetCategoryAsync(future, category);
        var today = await SeedHandEntryAsync(account, Today);
        Assert.Equal((1, -200m), await _service.GetFutureEntriesAsync(account, Today));

        Assert.Equal(1, await _service.ConvertFutureEntriesAsync(account, bankDeducts: false, today: Today));

        await using var db = _db.CreateDbContext();
        Assert.Equal(today, db.Transactions.Single().Id);
        var entry = db.ScheduledTransactions.Single();
        Assert.Equal(-200m, entry.Amount);
        Assert.Equal(Today.AddDays(5), entry.ExpectedDate);
        Assert.Equal("Card payment", entry.Payee);
        Assert.Equal("Check 101 January", entry.Memo);
        Assert.Equal(category, entry.CategoryId);
        Assert.False(entry.BankDeducts);
        // The balance is the bank's; moving a row out of the register doesn't touch it.
        Assert.Equal(1000m, db.Accounts.Single().CurrentBalance);
    }

    [Fact]
    public async Task ConvertingLeavesReconciledImportedSyncedAndMatchedRowsAlone()
    {
        var account = await SeedAccountAsync(1000m);
        var date = Today.AddDays(5);
        await SeedHandEntryAsync(account, date, ClearedStatus.Reconciled);
        await SeedHandEntryAsync(account, date, batch: Guid.NewGuid());
        await SeedRowAsync(account, -200m, date);
        await _service.MatchAsync(await SeedEntryAsync(account, -200m, date), await SeedHandEntryAsync(account, date));

        Assert.Equal(0, await _service.ConvertFutureEntriesAsync(account, bankDeducts: false, today: Today));
    }

    [Fact]
    public async Task ConvertingOneRowLeavesTheOthers()
    {
        var account = await SeedAccountAsync(1000m);
        var one = await SeedHandEntryAsync(account, Today.AddDays(5));
        var other = await SeedHandEntryAsync(account, Today.AddDays(6));

        await _service.ConvertFutureEntriesAsync(account, false, onlyTransactionId: one, today: Today);

        await using var db = _db.CreateDbContext();
        Assert.Equal(other, db.Transactions.Single().Id);
    }

    [Fact]
    public async Task ManualAccountKeepsItsFutureRows()
    {
        var account = await SeedAccountAsync(1000m, synced: false);
        await SeedHandEntryAsync(account, Today.AddDays(5));

        Assert.Equal(0, await _service.ConvertFutureEntriesAsync(account, bankDeducts: false, today: Today));
    }

    // A manual balance already includes the register's future rows. They mustn't lift the balance
    // that today's entries are paid from.
    [Fact]
    public async Task ManualAccountsFutureRowsCountOnlyAfterToday()
    {
        var account = await SeedAccountAsync(1000m, synced: false);
        await SeedRowAsync(account, 900m, Today.AddDays(10));
        await SeedEntryAsync(account, -150m, Today);
        await SeedEntryAsync(account, -20m, Today.AddDays(12));

        var forecast = await _service.GetForecastAsync(account, Today);

        Assert.Equal(100m, forecast!.StartingBalance);
        Assert.Equal([-50m, 830m], forecast.Rows.Select(r => r.ProjectedBalance));
        Assert.Equal(-50m, forecast.LowestBalance);
        Assert.Equal(830m, forecast.ProjectedBalance);
    }
}
