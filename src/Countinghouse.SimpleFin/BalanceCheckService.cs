using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;
using Countinghouse.Domain.Services;

namespace Countinghouse.SimpleFin;

public enum BalanceCheckStatus
{
    // The register accounts for the synced balance exactly.
    Balanced,

    // It doesn't. Difference says by how much, and Note names the likeliest reason.
    Off,

    // It doesn't, by exactly the scheduled payments the bank has already taken out of the balance
    // it publishes. Apart from Balanced because it rests on what the user logged, not on posted rows.
    ExplainedBySchedule,

    // The question doesn't apply to this account. Note says why.
    NotApplicable,
}

public sealed record AccountBalanceCheck
{
    public required int AccountId { get; init; }
    public required string AccountName { get; init; }
    public required BalanceCheckStatus Status { get; init; }

    // SyncedBalance - RegisterBalance. Positive means the register is short: money the bank
    // counts that we can't account for, which is what a silently-dropped transaction looks like.
    public decimal Difference { get; init; }

    // OpeningBalance + every posted row that isn't in the future. Not Account.CurrentBalance — for a synced account that
    // figure comes straight from the API and is exactly what this is being compared against.
    public decimal RegisterBalance { get; init; }
    public decimal SyncedBalance { get; init; }

    // Pending rows are excluded from RegisterBalance deliberately (see the service). Surfaced so
    // that a register whose visible running total disagrees with the figure here isn't a mystery.
    public int PendingCount { get; init; }

    // Hand-entered rows dated after today, left out of RegisterBalance and reported so the total
    // on screen and the figure here can be squared.
    public int FutureCount { get; init; }
    public decimal FutureTotal { get; init; }

    // Scheduled payments the bank holds back that the register doesn't show as posted yet.
    // Negative, like the amounts it sums. Zero when there are none.
    public decimal ScheduledDeductions { get; init; }

    // Why the check doesn't apply, or the likeliest reason it's off. Null when there's nothing
    // useful to add — an unexplained difference is the case that deserves a look.
    public string? Note { get; init; }

    public bool Applies => Status != BalanceCheckStatus.NotApplicable;
}

// Answers one question per account: does the register add up to the balance the bank reports?
//
// A too-narrow start-date lookback drops transactions *silently* — the balance stays right,
// because it comes straight from the API and BalanceCalculator no-ops for synced accounts, so the
// only symptom is a register that no longer sums to the displayed figure. This is the standing
// detector for that failure.
//
// Deliberately read-only and manually triggered. Nothing here writes, and in particular nothing
// here marks a row Reconciled: that's a one-way door the sync upsert refuses to walk back, so
// auto-marking on a match would progressively lock the register, and a match produced by two
// offsetting errors would lock in bad data and destroy the evidence. Automatic arithmetic,
// manual consequences.
public class BalanceCheckService(IDbContextFactory<CountinghouseContext> factory)
{
    public async Task<List<AccountBalanceCheck>> CheckAllAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.Accounts.AsNoTracking()
            .Where(a => !a.IsClosed)
            .OrderBy(a => a.Name)
            .ToListAsync(cancellationToken);
        return await CheckAsync(db, accounts, Today, LocalToday, cancellationToken);
    }

    public async Task<AccountBalanceCheck?> CheckAccountAsync(
        int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
            return null;
        var results = await CheckAsync(db, [account], Today, LocalToday, cancellationToken);
        return results[0];
    }

    // "Future" is the user's own calendar. The server's UTC date is a day ahead every evening west
    // of Greenwich, which would count tomorrow's rows a few hours early.
    private static DateOnly LocalToday => DateOnly.FromDateTime(DateTime.Today);

    private static DateOnly Today => SyncCutoffCalculator.ServerToday(DateTimeOffset.UtcNow);

    // An account has to be synced to have an independent figure to check against; has to keep a
    // register for there to be anything to add up; and has to have synced at least once for the
    // balance to mean anything.
    private static string? NotApplicableReason(Account account)
    {
        if (!account.IsSynced)
            return "Not synced — its balance is derived from the register, so this would always agree.";
        if (!account.SyncsTransactions)
            return "Tracks a balance only, so there is no register to add up.";
        if (account.BalanceAsOf is null)
            return "Has never synced, so there is no bank balance to check against.";
        return null;
    }

    // `today` is a parameter rather than read from the clock, exactly as SyncCutoffCalculator
    // takes it — the gap explanation is measured against it, and a test that can't fix it can't
    // exercise the boundary it's describing.
    internal static async Task<List<AccountBalanceCheck>> CheckAsync(
        CountinghouseContext db,
        List<Account> accounts,
        DateOnly today,
        DateOnly? localToday = null,
        CancellationToken cancellationToken = default)
    {
        var checkable = accounts.Where(a => NotApplicableReason(a) is null).Select(a => a.Id).ToList();

        // Rows entered by hand for a date that hasn't come. The bank can't have counted them, so
        // neither does the check, and they say nothing about how far the history reaches.
        var future = await db.Transactions.AsNoTracking()
            .Where(ScheduledTransactionService.IsFutureHandEntry(localToday ?? today))
            .Where(t => checkable.Contains(t.AccountId) && !t.Pending)
            .Select(t => new { t.Id, t.AccountId, t.Amount })
            .ToListAsync(cancellationToken);
        var futureIds = future.Select(t => t.Id).ToList();
        var futureByAccount = future.ToLookup(t => t.AccountId, t => t.Amount);

        // Summed in memory, as everywhere else that touches money: SQLite stores decimal as TEXT
        // and can't aggregate it server-side. Pending is a bool, so that filter does run in SQL
        // and keeps the payload to the rows that actually count.
        var postedAmounts = await db.Transactions.AsNoTracking()
            .Where(t => checkable.Contains(t.AccountId) && !t.Pending && !futureIds.Contains(t.Id))
            .Select(t => new { t.AccountId, t.Amount })
            .ToListAsync(cancellationToken);

        var pendingCounts = await db.Transactions.AsNoTracking()
            .Where(t => checkable.Contains(t.AccountId) && t.Pending)
            .GroupBy(t => t.AccountId)
            .Select(g => new { AccountId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var lastKnownDates = await db.Transactions.AsNoTracking()
            .Where(t => checkable.Contains(t.AccountId) && !futureIds.Contains(t.Id))
            .GroupBy(t => t.AccountId)
            .Select(g => new { AccountId = g.Key, Last = g.Max(t => t.PostedDate) })
            .ToListAsync(cancellationToken);

        // Open entries, and matched ones whose transaction is still pending: neither is in the
        // posted sum, and the bank has deducted both. A pending row the bank later republished
        // under a new id never posts, so a matched entry stops counting once it's long past.
        var staleBefore = today.AddDays(-2 * ScheduledTransactionService.OverdueAfterDays);
        var deductions = (await db.ScheduledTransactions.AsNoTracking()
                .Where(s => checkable.Contains(s.AccountId) && s.BankDeducts && s.DismissedAt == null
                            && (s.MatchedTransactionId == null
                                || (s.MatchedTransaction!.Pending && s.ExpectedDate >= staleBefore)))
                .ToListAsync(cancellationToken))
            .ToLookup(s => s.AccountId);

        var postedByAccount = postedAmounts
            .GroupBy(t => t.AccountId)
            .ToDictionary(g => g.Key, g => g.Sum(t => t.Amount));
        var pendingByAccount = pendingCounts.ToDictionary(p => p.AccountId, p => p.Count);
        var lastKnownByAccount = lastKnownDates.ToDictionary(d => d.AccountId, d => d.Last);

        return accounts.Select(account =>
        {
            if (NotApplicableReason(account) is { } reason)
            {
                return new AccountBalanceCheck
                {
                    AccountId = account.Id,
                    AccountName = account.Name,
                    Status = BalanceCheckStatus.NotApplicable,
                    SyncedBalance = account.CurrentBalance,
                    Note = reason,
                };
            }

            var posted = postedByAccount.GetValueOrDefault(account.Id);
            var registerBalance = account.OpeningBalance + posted;
            var difference = account.CurrentBalance - registerBalance;
            var lastKnown = lastKnownByAccount.TryGetValue(account.Id, out var known)
                ? (DateOnly?)known
                : null;

            // An entry logged since the bank's last reading may or may not be in it (it could have
            // been scheduled days before it was logged), so either total counts as an explanation.
            var allScheduled = deductions[account.Id].Sum(s => s.Amount);
            var inFeed = deductions[account.Id].Where(s => s.IsInFeedBalance(account)).Sum(s => s.Amount);
            var scheduled = difference == allScheduled ? allScheduled : inFeed;

            var status = difference == 0m ? BalanceCheckStatus.Balanced
                : difference == scheduled ? BalanceCheckStatus.ExplainedBySchedule
                : BalanceCheckStatus.Off;

            return new AccountBalanceCheck
            {
                AccountId = account.Id,
                AccountName = account.Name,
                Status = status,
                ScheduledDeductions = scheduled,
                Difference = difference,
                RegisterBalance = registerBalance,
                SyncedBalance = account.CurrentBalance,
                FutureCount = futureByAccount[account.Id].Count(),
                FutureTotal = futureByAccount[account.Id].Sum(),
                PendingCount = pendingByAccount.GetValueOrDefault(account.Id),
                Note = status switch
                {
                    BalanceCheckStatus.Balanced => null,
                    BalanceCheckStatus.ExplainedBySchedule =>
                        $"The bank has already taken out {Math.Abs(scheduled):C2} of scheduled payments "
                        + "that haven't posted. Counting those, the register balances.",
                    _ when scheduled != 0m =>
                        $"Scheduled payments account for {Math.Abs(scheduled):C2} the bank has already "
                        + $"taken out, which leaves {Math.Abs(difference - scheduled):C2} unexplained."
                        + (ExplainDifference(account, lastKnown, today, difference - scheduled) is { } more
                            ? " " + more : ""),
                    _ => ExplainDifference(account, lastKnown, today, difference),
                },
            };
        }).ToList();
    }

    // Only ever consulted for an account that didn't balance. A known gap is reported as the
    // likely cause rather than used to suppress the check: if such an account balances anyway,
    // that is proof nothing was dropped, and discarding that proof to avoid displaying a
    // difference we already know how to explain would be the worse trade.
    private static string? ExplainDifference(
        Account account, DateOnly? lastKnown, DateOnly today, decimal difference)
    {
        if (lastKnown is null)
            return "The register is empty, so there is nothing to add up yet.";

        var cutoff = new AccountCutoff(
            account.Id, account.SimpleFinAccountId, null, lastKnown, account.SyncsTransactions);

        if (cutoff.UnreachableGap(today) is not { } gap)
        {
            // A register holding *more* than the bank reports can't be a dropped inflow, and the
            // likeliest cause isn't a missing row at all: some banks publish a balance that is
            // posted minus scheduled outgoing payments, so money already deducted for a payment
            // not yet published as a transaction shows up exactly like this. Point at the
            // account's scheduled/pending payments before sending anyone hunting for a lost row.
            if (difference < 0m)
                return "The register holds more than the bank reports. Some banks subtract scheduled "
                       + "or pending payments from the balance they publish without listing them as "
                       + "transactions — check the account's scheduled payments before treating this "
                       + "as a missing transaction.";
            return null;
        }

        var (from, to) = gap;
        return $"History stops at {lastKnown:M/d/yyyy}, before the "
               + $"{SyncCutoffCalculator.MaxLookbackDays}-day sync window opens. Anything dated "
               + $"{from:M/d/yyyy}–{to:M/d/yyyy} is out of SimpleFIN's reach and can only be "
               + "restored from a fresh QIF export.";
    }
}
