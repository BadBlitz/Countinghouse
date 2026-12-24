using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class ScheduledSeriesServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ScheduledSeriesService _series;
    private readonly ScheduledTransactionService _scheduled;

    private static readonly DateOnly Today = new(2026, 1, 20);

    public ScheduledSeriesServiceTests()
    {
        _series = new ScheduledSeriesService(_db);
        _scheduled = new ScheduledTransactionService(_db);
    }

    public void Dispose() => _db.Dispose();

    private async Task<int> SeedAccountAsync()
    {
        await using var db = _db.CreateDbContext();
        var account = new Account
        {
            Name = "Checking", AccountType = AccountType.Checking, CurrentBalance = 5000m,
            BalanceAsOf = new DateTime(2026, 1, 20),
            SimpleFinConnection = new SimpleFinConnection { InstitutionLabel = "Main Bank", EncryptedAccessUrl = "x" },
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    private static ScheduledSeries Bill(
        int accountId, DateOnly start, int every = 1, RepeatUnit unit = RepeatUnit.Months, DateOnly? end = null) => new()
    {
        AccountId = accountId, Amount = -100m, Payee = "Home loan", Memo = "Loan", StartDate = start,
        RepeatEvery = every, RepeatUnit = unit, EndDate = end,
    };

    private async Task<ScheduledSeries> AddAsync(ScheduledSeries series, DateOnly? today = null)
    {
        Assert.Null(await _series.AddAsync(series, today ?? Today));
        return (await _series.GetSeriesAsync()).Last().Series;
    }

    // As the page does it: the stored series, with StartDate standing for the next payment.
    private async Task<ScheduledSeries> EditableAsync()
    {
        var row = (await _series.GetSeriesAsync()).Single();
        row.Series.StartDate = row.NextDate!.Value;
        return row.Series;
    }

    private async Task<int> GenerateAsync(DateOnly today)
    {
        await using var db = _db.CreateDbContext();
        return await ScheduledSeriesGenerator.GenerateAsync(db, today);
    }

    private List<ScheduledTransaction> Entries()
    {
        using var db = _db.CreateDbContext();
        return db.ScheduledTransactions.OrderBy(s => s.ExpectedDate).ToList();
    }

    private async Task<int> PayAsync(int accountId, decimal amount, DateOnly date, string payee = "LOAN CO PYMT 48213")
    {
        await using var db = _db.CreateDbContext();
        var row = new Transaction
        {
            AccountId = accountId, Amount = amount, PostedDate = date, Payee = payee,
            Source = TransactionSource.SimpleFin, ExternalId = Guid.NewGuid().ToString(),
        };
        db.Transactions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    [Theory]
    [InlineData(14, 1)]
    [InlineData(15, 0)]
    public async Task PaymentAppearsFourteenDaysAhead(int daysAway, int expected)
    {
        await AddAsync(Bill(await SeedAccountAsync(), Today.AddDays(daysAway)));

        Assert.Equal(expected, Entries().Count);
        Assert.Equal(Today.AddDays(daysAway), (await _series.GetSeriesAsync()).Single().NextDate);
    }

    [Fact]
    public async Task GeneratingAgainAddsNothingEvenAfterDismissingOrMovingAnEntry()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        var entries = Entries();
        Assert.Equal([Today, Today.AddDays(7), Today.AddDays(14)], entries.Select(e => e.ExpectedDate));
        await _scheduled.DismissAsync(entries[0].Id);
        entries[1].ExpectedDate = Today.AddDays(9);
        await _scheduled.UpdateAsync(entries[1]);

        Assert.Equal(0, await GenerateAsync(Today));

        Assert.Equal(1, await GenerateAsync(Today.AddDays(7)));
        Assert.Equal(4, Entries().Count);
    }

    [Fact]
    public async Task CatchesUpOnWhatWasMissed()
    {
        await AddAsync(Bill(await SeedAccountAsync(), Today));

        await GenerateAsync(new DateOnly(2026, 4, 10));

        Assert.Equal([1, 2, 3, 4], Entries().Select(e => e.ExpectedDate.Month));
    }

    [Theory]
    [InlineData(1, RepeatUnit.Months, "2026-01-31,2026-02-28,2026-03-31,2026-04-30")]
    [InlineData(3, RepeatUnit.Months, "2026-01-31,2026-04-30")]
    [InlineData(45, RepeatUnit.Days, "2026-01-31,2026-03-17,2026-05-01")]
    [InlineData(6, RepeatUnit.Weeks, "2026-01-31,2026-03-14,2026-04-25")]
    [InlineData(1, RepeatUnit.Years, "2026-01-31")]
    public async Task DueDatesAreCountedFromTheFirst(int every, RepeatUnit unit, string expected)
    {
        await AddAsync(Bill(await SeedAccountAsync(), new DateOnly(2026, 1, 31), every, unit));

        await GenerateAsync(new DateOnly(2026, 4, 20));

        Assert.Equal(expected.Split(',').Select(DateOnly.Parse), Entries().Select(e => e.ExpectedDate));
    }

    [Fact]
    public async Task StopsAtTheEndDate()
    {
        await AddAsync(Bill(await SeedAccountAsync(), Today, end: Today.AddMonths(1)));

        await GenerateAsync(Today.AddMonths(6));

        Assert.Equal(2, Entries().Count);
    }

    [Fact]
    public async Task NextPaymentUsesTheLastMatchedAmount()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        var entries = Entries();
        entries[2].Amount = -150m; // the user knows this one already
        await _scheduled.UpdateAsync(entries[2]);
        var paid = await PayAsync(account, -112m, Today);

        Assert.Null(await _scheduled.MatchAsync(entries[0].Id, paid));

        Assert.Equal([-100m, -112m, -150m], Entries().Select(e => e.Amount));
        Assert.Equal(-112m, (await _series.GetSeriesAsync()).Single().Series.Amount);

        await _scheduled.UnmatchAsync(paid);

        Assert.Equal([-100m, -100m, -150m], Entries().Select(e => e.Amount));
        Assert.Equal(-100m, (await _series.GetSeriesAsync()).Single().Series.Amount);
    }

    [Fact]
    public async Task SettlingAnOlderPaymentLateDoesNotUndoANewerAmount()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        var entries = Entries();
        await _scheduled.MatchAsync(entries[1].Id, await PayAsync(account, -120m, Today.AddDays(7)));

        await _scheduled.MatchAsync(entries[0].Id, await PayAsync(account, -90m, Today));

        Assert.Equal(-120m, (await _series.GetSeriesAsync()).Single().Series.Amount);
        Assert.Equal(-120m, Entries()[2].Amount);
    }

    // The amount differs, so only the bank's name for the last payment identifies it.
    [Theory]
    [InlineData("LOAN CO PYMT 77120", -118, true)]
    [InlineData("OTHER STORE", -118, false)]
    [InlineData("LOAN CO PYMT 77120", 118, false)]
    public async Task ChangedAmountIsOfferedWhenThePayeeIsTheOneLastMatched(string payee, int amount, bool offered)
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        await _scheduled.MatchAsync(Entries()[0].Id, await PayAsync(account, -100m, Today));
        await PayAsync(account, amount, Today.AddDays(8), payee);

        var forecast = await _scheduled.GetForecastAsync(account, Today);

        Assert.Equal(offered ? 1 : 0, forecast!.Rows[0].PossibleMatches.Count);
    }

    [Fact]
    public async Task EditingDetailsUpdatesOpenEntriesButKeepsMatchedOnesAndOneOffCorrections()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        var entries = Entries();
        await _scheduled.MatchAsync(entries[0].Id, await PayAsync(account, -100m, Today));
        entries[1].Memo = "Includes a fee";
        await _scheduled.UpdateAsync(entries[1]);

        var edited = await EditableAsync();
        (edited.Payee, edited.Memo, edited.Amount) = ("New lender", "Transferred", -130m);
        Assert.Null(await _series.UpdateAsync(edited, Today));

        var after = Entries();
        Assert.Equal(entries.Select(e => e.Id), after.Select(e => e.Id));
        Assert.Equal(["Home loan", "New lender", "New lender"], after.Select(e => e.Payee));
        Assert.Equal(["Loan", "Includes a fee", "Transferred"], after.Select(e => e.Memo));
        Assert.Equal([-100m, -130m, -130m], after.Select(e => e.Amount));
    }

    [Fact]
    public async Task ChangingTheTimetableReplacesOpenEntriesOnly()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        await _scheduled.MatchAsync(Entries()[0].Id, await PayAsync(account, -100m, Today));

        var edited = await EditableAsync();
        (edited.StartDate, edited.RepeatEvery) = (Today.AddDays(8), 2);
        Assert.Null(await _series.UpdateAsync(edited, Today));

        Assert.Equal([Today, Today.AddDays(8)], Entries().Select(e => e.ExpectedDate));
        await GenerateAsync(Today.AddDays(10));
        Assert.Equal(Today.AddDays(22), Entries().Last().ExpectedDate);
    }

    [Fact]
    public async Task MovingTheEndDateInAndBackOutRestoresWhatItRemoved()
    {
        await AddAsync(Bill(await SeedAccountAsync(), Today, 1, RepeatUnit.Weeks));

        var edited = await EditableAsync();
        edited.EndDate = Today.AddDays(7);
        await _series.UpdateAsync(edited, Today);
        Assert.Equal(2, Entries().Count);

        edited = await EditableAsync();
        edited.EndDate = null;
        await _series.UpdateAsync(edited, Today);
        Assert.Equal(3, Entries().Count);
    }

    [Fact]
    public async Task EndingRemovesUpcomingEntriesAndKeepsOverdueAndMatchedOnes()
    {
        var account = await SeedAccountAsync();
        var series = await AddAsync(Bill(account, Today, 1, RepeatUnit.Weeks));
        await _scheduled.MatchAsync(Entries()[0].Id, await PayAsync(account, -100m, Today));
        var later = Today.AddDays(9);
        await GenerateAsync(later);

        await _series.EndAsync(series.Id, later);

        Assert.Equal([Today, Today.AddDays(7)], Entries().Select(e => e.ExpectedDate));
        Assert.Empty(await _series.GetSeriesAsync());
        Assert.Equal(0, await GenerateAsync(later.AddMonths(2)));
    }

    [Fact]
    public async Task RejectsWhatCannotRepeat()
    {
        var account = await SeedAccountAsync();
        Assert.NotNull(await _series.AddAsync(Bill(account, Today.AddDays(-1)), Today));
        Assert.NotNull(await _series.AddAsync(Bill(account, Today, every: 0), Today));
        Assert.NotNull(await _series.AddAsync(Bill(account, Today, end: Today.AddDays(-1)), Today));
        Assert.NotNull(await _series.AddAsync(Bill(account + 1, Today), Today));
        Assert.Empty(Entries());
    }

    [Fact]
    public async Task ClosedAccountGetsNoNewEntries()
    {
        var account = await SeedAccountAsync();
        await AddAsync(Bill(account, Today));
        await using (var db = _db.CreateDbContext())
        {
            db.Accounts.Single().IsClosed = true;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await GenerateAsync(Today.AddMonths(3)));
    }
}
