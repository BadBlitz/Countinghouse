using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

public sealed record ScheduledRow(
    ScheduledTransaction Entry,
    decimal ProjectedBalance,
    // The bank's balance already reflects it, so it didn't move ProjectedBalance.
    bool AlreadyDeducted,
    bool Overdue,
    IReadOnlyList<Transaction> PossibleMatches);

// Where an account's balance is heading once every open scheduled entry has happened.
public sealed record AccountForecast
{
    public required int AccountId { get; init; }

    // Today's balance plus the feed's pending rows, before anything scheduled or dated ahead.
    public required decimal StartingBalance { get; init; }

    // Soonest first.
    public required IReadOnlyList<ScheduledRow> Rows { get; init; }
    public required decimal ProjectedBalance { get; init; }

    // The lowest end-of-day balance on the way there, today included.
    public required decimal LowestBalance { get; init; }
    public required DateOnly LowestDate { get; init; }

    // Null when the account has no floor worth warning about.
    public decimal? Minimum { get; init; }

    public bool BelowMinimum => LowestBalance < Minimum;
    public int OverdueCount => Rows.Count(r => r.Overdue);
}

public class ScheduledTransactionService(IDbContextFactory<CountinghouseContext> factory)
{
    // An entry this many days past its date without a match is flagged, but still counted: a
    // payment that never went out is money the user still owes.
    public const int OverdueAfterDays = 7;

    // How far from the expected date a transaction of the same amount is offered as a possible
    // match. Payments land late more often than early.
    public const int PossibleMatchDaysBefore = 3;
    public const int PossibleMatchDaysAfter = 7;

    // How far either side of the expected date the by-hand match list reaches.
    public const int ManualMatchDays = 30;

    // A hand-entered register row dated after today: money that hasn't moved, entered as if it had.
    // Rows from the feed or an import are the bank's or Quicken's word and aren't second-guessed.
    public static Expression<Func<Transaction, bool>> IsFutureHandEntry(DateOnly today) =>
        t => t.PostedDate > today && t.Source == TransactionSource.Manual && t.ImportBatchId == null;

    // Whether a future-dated entry on this account belongs here rather than in the register. Only
    // where a sync will bring the real transaction: with no feed there is nothing to match it to,
    // and on a manual account the register is the balance.
    public static bool SchedulesFutureEntries(Account account) =>
        account.IsSynced && account.SyncsTransactions;

    // How many rows ConvertFutureEntriesAsync would move, and what they add up to.
    public async Task<(int Count, decimal Total)> GetFutureEntriesAsync(int accountId, DateOnly? today = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var amounts = await Convertible(db, accountId, today ?? Today).Select(t => t.Amount).ToListAsync();
        return (amounts.Count, amounts.Sum());
    }

    // Replaces hand-entered future rows with scheduled entries, so the real transaction is matched
    // when it arrives instead of landing beside them. Returns how many were moved.
    //
    // bankDeducts is the caller's to ask about: whether the bank has already taken these out can't
    // be read off the rows, and guessing yes would overstate the projected balance.
    public async Task<int> ConvertFutureEntriesAsync(
        int accountId, bool bankDeducts, int? onlyTransactionId = null, DateOnly? today = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await Convertible(db, accountId, today ?? Today)
            .Where(t => onlyTransactionId == null || t.Id == onlyTransactionId)
            .ToListAsync();
        if (rows.Count == 0)
            return 0;

        foreach (var row in rows)
        {
            var entry = new ScheduledTransaction { AccountId = accountId, CreatedAt = DateTime.Now };
            CopyEditable(FromTransaction(row, bankDeducts), entry);
            db.ScheduledTransactions.Add(entry);
        }
        db.Transactions.RemoveRange(rows);
        await db.SaveChangesAsync();
        await BalanceCalculator.RecalculateAsync(db, accountId);
        return rows.Count;
    }

    // An entry has no check number of its own, so one is kept in the memo.
    public static ScheduledTransaction FromTransaction(Transaction row, bool bankDeducts) => new()
    {
        AccountId = row.AccountId,
        ExpectedDate = row.PostedDate,
        Amount = row.Amount,
        Payee = row.Payee,
        Memo = string.IsNullOrWhiteSpace(row.CheckNumber)
            ? row.Memo
            : $"Check {row.CheckNumber.Trim()} {row.Memo}".Trim(),
        CategoryId = row.CategoryId,
        BankDeducts = bankDeducts,
    };

    // Reconciled rows are part of a closed statement, and a matched row already has its entry.
    private static IQueryable<Transaction> Convertible(CountinghouseContext db, int accountId, DateOnly today) =>
        db.Transactions
            .Where(IsFutureHandEntry(today))
            .Where(t => t.AccountId == accountId
                        && t.ClearedStatus != ClearedStatus.Reconciled
                        && t.Account!.SimpleFinConnectionId != null
                        && !db.ScheduledTransactions.Any(s => s.MatchedTransactionId == t.Id));

    // Returns an error message, or null when it saved.
    public async Task<string?> AddAsync(ScheduledTransaction entry)
    {
        if (Validate(entry) is { } error)
            return error;

        await using var db = await factory.CreateDbContextAsync();
        var added = new ScheduledTransaction { AccountId = entry.AccountId, CreatedAt = DateTime.Now };
        CopyEditable(entry, added);
        db.ScheduledTransactions.Add(added);
        await db.SaveChangesAsync();
        return null;
    }

    public async Task<string?> UpdateAsync(ScheduledTransaction edited)
    {
        if (Validate(edited) is { } error)
            return error;

        await using var db = await factory.CreateDbContextAsync();
        var entry = await FindOpenAsync(db, edited.Id);
        if (entry is null)
            return NoLongerOpen;
        CopyEditable(edited, entry);
        await db.SaveChangesAsync();
        return null;
    }

    public async Task DismissAsync(int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var entry = await FindOpenAsync(db, id);
        if (entry is null)
            return;
        entry.DismissedAt = DateTime.Now;
        await db.SaveChangesAsync();
    }

    public async Task<string?> MatchAsync(int id, int transactionId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var entry = await FindOpenAsync(db, id);
        if (entry is null)
            return NoLongerOpen;

        var row = await db.Transactions.FirstOrDefaultAsync(
            t => t.Id == transactionId && t.AccountId == entry.AccountId);
        if (row is null)
            return "That transaction no longer exists.";
        if (await db.ScheduledTransactions.AnyAsync(s => s.MatchedTransactionId == transactionId))
            return "That transaction is already matched to another scheduled entry.";

        ScheduledMatcher.Link(entry, row);
        await ScheduledSeriesGenerator.FollowAmountAsync(db, entry, row.Amount);
        await db.SaveChangesAsync();
        return null;
    }

    // Keyed by the real transaction, because that's the row on screen once a match is made.
    public async Task UnmatchAsync(int transactionId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var entry = await db.ScheduledTransactions
            .Include(s => s.MatchedTransaction)
            .FirstOrDefaultAsync(s => s.MatchedTransactionId == transactionId);
        if (entry?.MatchedTransaction is null)
            return;

        var rules = await db.CategoryRules.AsNoTracking().Where(r => r.IsEnabled).ToListAsync();
        var settledAt = entry.MatchedTransaction.Amount;
        ScheduledMatcher.Unlink(entry, entry.MatchedTransaction, rules);
        // Undoes what the match taught the series, unless something else has set the amount since.
        if (await db.ScheduledSeries.AnyAsync(s => s.Id == entry.SeriesId && s.Amount == settledAt))
            await ScheduledSeriesGenerator.FollowAmountAsync(db, entry, entry.Amount);
        await db.SaveChangesAsync();
    }

    public async Task<HashSet<int>> GetMatchedTransactionIdsAsync(int accountId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.ScheduledTransactions.AsNoTracking()
            .Where(s => s.AccountId == accountId && s.MatchedTransactionId != null)
            .Select(s => s.MatchedTransactionId!.Value)
            .ToHashSetAsync();
    }

    // Transactions an entry could be matched to by hand, closest amount first. Any amount, because
    // the bill that wasn't the estimate is the reason to match by hand at all.
    public async Task<List<Transaction>> GetMatchCandidatesAsync(int id, int limit = 25)
    {
        await using var db = await factory.CreateDbContextAsync();
        var entry = await db.ScheduledTransactions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (entry is null)
            return [];

        var rows = await UnmatchedAsync(db, [entry.AccountId],
            entry.ExpectedDate.AddDays(-ManualMatchDays), entry.ExpectedDate.AddDays(ManualMatchDays));
        return rows
            .OrderBy(t => Math.Abs(t.Amount - entry.Amount))
            .ThenBy(t => Math.Abs(t.PostedDate.DayNumber - entry.ExpectedDate.DayNumber))
            .Take(limit)
            .ToList();
    }

    public async Task<AccountForecast?> GetForecastAsync(int accountId, DateOnly? today = null) =>
        (await ForecastAsync(accountId, today ?? Today)).GetValueOrDefault(accountId);

    // Open accounts with at least one open entry, by account id.
    public Task<Dictionary<int, AccountForecast>> GetForecastsAsync(DateOnly? today = null) =>
        ForecastAsync(null, today ?? Today);

    private const string NoLongerOpen = "That scheduled entry has already been matched or dismissed.";

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    private async Task<Dictionary<int, AccountForecast>> ForecastAsync(int? accountId, DateOnly today)
    {
        await using var db = await factory.CreateDbContextAsync();
        var entries = await db.ScheduledTransactions.AsNoTracking()
            .Include(s => s.Account)
            .Include(s => s.Category).ThenInclude(c => c!.ParentCategory)
            .Where(s => s.DismissedAt == null && s.MatchedTransactionId == null)
            .Where(s => accountId == null ? !s.Account!.IsClosed : s.AccountId == accountId)
            .ToListAsync();
        if (entries.Count == 0)
            return [];

        var accountIds = entries.Select(s => s.AccountId).Distinct().ToList();

        // A synced balance leaves pending rows out, so they're added here, except one matched to
        // an entry the bank deducted up front: that money is already gone from the balance.
        var pending = (await db.Transactions.AsNoTracking()
                .Where(t => accountIds.Contains(t.AccountId) && t.Pending
                            && t.Account!.SimpleFinConnectionId != null
                            && !db.ScheduledTransactions.Any(s => s.MatchedTransactionId == t.Id && s.BankDeducts))
                .Select(t => new { t.AccountId, t.Amount })
                .ToListAsync())
            .ToLookup(t => t.AccountId, t => t.Amount);

        // A manual balance is the sum of its register, future rows included. Those are held back
        // until after today, or the projection would start from money that hasn't moved.
        var future = (await db.Transactions.AsNoTracking()
                .Where(t => accountIds.Contains(t.AccountId) && t.PostedDate > today
                            && t.Account!.SimpleFinConnectionId == null)
                .Select(t => new { t.AccountId, t.Amount })
                .ToListAsync())
            .ToLookup(t => t.AccountId, t => t.Amount);

        var nearby = (await UnmatchedAsync(db, accountIds,
                entries.Min(s => s.ExpectedDate).AddDays(-PossibleMatchDaysBefore),
                entries.Max(s => s.ExpectedDate).AddDays(PossibleMatchDaysAfter)))
            .ToLookup(t => t.AccountId);

        // What the bank called each series' most recent payment. A repeating bill whose amount
        // changes can be recognised by that when the amount alone wouldn't offer it.
        var seriesIds = entries.Where(s => s.SeriesId != null).Select(s => s.SeriesId!.Value).Distinct().ToList();
        var seriesPayees = (await db.ScheduledTransactions.AsNoTracking()
                .Where(s => s.SeriesId != null && seriesIds.Contains(s.SeriesId.Value)
                            && s.MatchedTransactionId != null && s.FeedPayee != null)
                .Select(s => new { SeriesId = s.SeriesId!.Value, s.SeriesDueDate, s.FeedPayee })
                .ToListAsync())
            .GroupBy(s => s.SeriesId)
            .ToDictionary(g => g.Key, g => PayeeNormalizer.Normalize(g.MaxBy(s => s.SeriesDueDate)!.FeedPayee));

        return entries.GroupBy(s => s.AccountId).ToDictionary(
            g => g.Key,
            g => Project(g.First().Account!, g, pending[g.Key].Sum(), future[g.Key].Sum(),
                nearby[g.Key].ToList(), seriesPayees, today));
    }

    private static AccountForecast Project(
        Account account,
        IEnumerable<ScheduledTransaction> entries,
        decimal pending,
        decimal future,
        List<Transaction> nearby,
        Dictionary<int, string> seriesPayees,
        DateOnly today)
    {
        var start = account.CurrentBalance + pending - future;
        var balance = start;
        var (lowest, lowestDate) = (start, today);
        var rows = new List<ScheduledRow>();

        // A late entry hasn't happened yet, so the soonest it can is today.
        foreach (var day in entries
                     .GroupBy(s => s.ExpectedDate < today ? today : s.ExpectedDate)
                     .OrderBy(g => g.Key))
        {
            if (day.Key > today)
                AddFuture();

            foreach (var entry in day.OrderBy(s => s.ExpectedDate).ThenBy(s => s.Id))
            {
                var deducted = entry.IsInFeedBalance(account);
                if (!deducted)
                    balance += entry.Amount;

                rows.Add(new ScheduledRow(
                    entry, balance, deducted,
                    Overdue: entry.ExpectedDate.AddDays(OverdueAfterDays) < today,
                    nearby
                        .Where(t => IsPossibleMatch(entry, t, seriesPayees))
                        .OrderBy(t => t.PostedDate)
                        .ToList()));
            }

            // Judged at the end of the day: which of a day's entries lands first isn't known.
            if (balance < lowest)
                (lowest, lowestDate) = (balance, day.Key);
        }

        AddFuture();

        return new AccountForecast
        {
            AccountId = account.Id,
            StartingBalance = start,
            Rows = rows,
            ProjectedBalance = balance,
            LowestBalance = lowest,
            LowestDate = lowestDate,
            // Cash accounts shouldn't go below zero even when no minimum was set. A card or a
            // loan lives below zero, so there only an explicit minimum means anything.
            Minimum = account.MinimumBalance
                      ?? (account.AccountType is AccountType.Checking or AccountType.Savings ? 0m : null),
        };

        // All at once, right after today: the same order the register lists them in.
        void AddFuture()
        {
            balance += future;
            future = 0m;
        }
    }

    private static bool IsPossibleMatch(
        ScheduledTransaction entry, Transaction row, Dictionary<int, string> seriesPayees)
    {
        if (row.PostedDate < entry.ExpectedDate.AddDays(-PossibleMatchDaysBefore)
            || row.PostedDate > entry.ExpectedDate.AddDays(PossibleMatchDaysAfter))
            return false;
        if (row.Amount == entry.Amount)
            return true;
        return entry.SeriesId is { } id
               && Math.Sign(row.Amount) == Math.Sign(entry.Amount)
               && seriesPayees.TryGetValue(id, out var payee)
               && payee.Length > 0
               && PayeeNormalizer.Normalize(row.Payee) == payee;
    }

    private static Task<List<Transaction>> UnmatchedAsync(
        CountinghouseContext db, List<int> accountIds, DateOnly from, DateOnly to) =>
        db.Transactions.AsNoTracking()
            .Where(t => accountIds.Contains(t.AccountId) && t.PostedDate >= from && t.PostedDate <= to
                        && !db.ScheduledTransactions.Any(s => s.MatchedTransactionId == t.Id))
            .ToListAsync();

    private static Task<ScheduledTransaction?> FindOpenAsync(CountinghouseContext db, int id) =>
        db.ScheduledTransactions.FirstOrDefaultAsync(
            s => s.Id == id && s.DismissedAt == null && s.MatchedTransactionId == null);

    private static string? Validate(ScheduledTransaction entry) =>
        string.IsNullOrWhiteSpace(entry.Payee) ? "Payee is required."
        : entry.Amount == 0m ? "Amount is required."
        : null;

    private static void CopyEditable(ScheduledTransaction from, ScheduledTransaction to)
    {
        to.ExpectedDate = from.ExpectedDate;
        to.Amount = from.Amount;
        to.Payee = from.Payee.Trim();
        to.Memo = string.IsNullOrWhiteSpace(from.Memo) ? null : from.Memo.Trim();
        to.CategoryId = from.CategoryId;
        // Banks hold back money going out, never credit money that hasn't arrived.
        to.BankDeducts = from.BankDeducts && from.Amount < 0m;
    }
}
